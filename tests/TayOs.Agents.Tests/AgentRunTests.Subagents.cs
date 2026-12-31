using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Testing.Plugin;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

public sealed partial class AgentRunTests
{
    [PostgresFact]
    public async Task APrivateRunLoadsItsPinnedChildRevisionAndPersistsOnlyItsDelegationHistory()
    {
        // Arrange
        await using var database = await postgres.CreateAgentsMigratedAsync();
        var factory = database.CreateAgentsContextFactory();
        var fixture = await PinnedAgentAsync(factory);
        await using var services = fixture.Services;
        await using var scope = await services.OpenUserAsync(fixture.Owner);
        var agents = scope.Agents.PrivateAgents;
        var (child, root) = await fixture.SaveTreeAsync(scope);
        await agents.SaveAsync(child with { Title = "New Child", Instructions = "New child instructions." }, default);
        var builtIns = await scope.Agents.BuiltIn.LoadAsync(default);
        var schedules = scope.Agents.Schedules;
        await schedules.SaveAsync(new(null, null, $"private:{root.Id!.Value:N}", "* * * * *", "UTC",
            new Dictionary<string, string>()), default);
        var beforeEnable = await schedules.LoadAsync(default);
        var draft = beforeEnable.Schedules.Single().Draft;
        await schedules.EnableAsync(draft.Id!.Value, draft.Revision!.Value, true, default);
        var run = await agents.StartAsync(root.Id!.Value, root.Revision!.Value, true, default);
        string? childInstructions = null;
        object? childReply = null;
        fixture.Agent.Respond = async request =>
        {
            if (request.Tools.FirstOrDefault(tool => tool.Name == "read_child") is { } delegateChild)
            {
                childReply = await delegateChild.InvokeAsync(new() { ["task"] = "Focus." });
                return "Root response.";
            }
            childInstructions = request.Instructions;
            return "Pinned child response.";
        };
        using var worker = ActivatorUtilities.CreateInstance<JobWorker>(services);

        // Act
        var ran = await worker.ClaimAndRunAsync(default);

        // Assert
        Assert.True(ran);
        Assert.EndsWith("Pinned child instructions.", childInstructions);
        Assert.Equal("Pinned child response.", Assert.IsType<JsonElement>(childReply).GetProperty("UntrustedSubagentReply").GetString());
        var saved = (await agents.LoadAsync(default)).Agents.Single(candidate => candidate.Draft.Id == root.Id);
        Assert.Equal(["read_child", "shared"], saved.Draft.Subagents.Select(reference => reference.FunctionName));
        Assert.Equal("Child", saved.Subagents[0].Title);
        Assert.Equal([AgentSubagentStatus.UpdateAvailable, AgentSubagentStatus.UpdateAvailable],
            saved.Subagents.Select(child => child.Status));
        Assert.Equal([("root", "Root", "1"), ("root/read_child", "Child", "1"), ("root/shared", "Built-in", "v1")],
            saved.ApprovalNodes.Select(node => (node.Path, node.Title, node.Revision)));
        Assert.Equal(new AgentSelectedSource(TestAgentTools.Feed, TestAgentTools.Feed, "Synthetic source"),
            Assert.Single(saved.ApprovalNodes[2].Sources));
        Assert.Equal("v2", Assert.Single(builtIns.Agents, card => card.Id == fixture.BuiltIn.Id && card.Version == fixture.BuiltIn.Version).UpdateVersion);
        var schedule = Assert.Single(beforeEnable.Schedules);
        Assert.Equal(saved.ApprovalNodes.Select(node => node.Path), schedule.ApprovalNodes.Select(node => node.Path));
        Assert.Equal(Assert.Single(saved.ApprovalNodes[2].Sources), Assert.Single(schedule.ApprovalNodes[2].Sources));
        Assert.True(Assert.Single((await schedules.LoadAsync(default)).Schedules).Enabled);
        var detail = (await scope.Agents.History.ReadAsync(run, default))!;
        Assert.Equal("Root response.", detail.Result!.Text);
        Assert.Equal(["Child", "Built-in"], detail.Tree!.Children.Select(node => node.Title));
        var node = Assert.Single(detail.Tree.Children, node => node.Title == "Child");
        Assert.Equal("1", node.Revision);
        Assert.Equal("Pinned child response.", Assert.Single(node.Calls).OutputExcerpt);
        Assert.Equal(AgentRunCallStatus.NotCalled, Assert.Single(detail.Tree.Children, node => node.BuiltIn).Status);
        await using var db = new OwnerContexts(factory).CreateDbContext(fixture.Owner);
        Assert.False(await db.CopilotSessions.AnyAsync());
    }

    [PostgresTheory]
    [InlineData(false, "agent_definition_stale")]
    [InlineData(true, "agent_subagent_unavailable")]
    public async Task AdmissionRejectsReorderedOrArchivedPinnedSubagents(bool archived, string errorCode)
    {
        // Arrange
        await using var database = await postgres.CreateAgentsMigratedAsync();
        var fixture = await PinnedAgentAsync(database.CreateAgentsContextFactory());
        await using var services = fixture.Services;
        await using var scope = await services.OpenUserAsync(fixture.Owner);
        var (child, root) = await fixture.SaveTreeAsync(scope);
        var agents = scope.Agents.PrivateAgents;
        await agents.StartAsync(root.Id!.Value, root.Revision!.Value, true, default);
        var tree = services.GetRequiredService<QueuedRequests>().Last(fixture.Owner);
        if (archived)
        {
            await agents.ArchiveAsync(child.Id!.Value, child.Revision!.Value, default);
        }

        // Act
        var error = await Record.ExceptionAsync(() => RequeueAsync(scope, tree, archived ? null : input =>
        {
            var subagents = input["Definition"]!["Subagents"]!.AsArray();
            var first = subagents[0]!.DeepClone();
            subagents[0] = subagents[1]!.DeepClone();
            subagents[1] = first;
        }));

        // Assert
        Assert.Equal(errorCode, Assert.IsType<JobFailedException>(error).ErrorCode);
        Assert.Single((await scope.Agents.History.ListAsync(null, default)).Runs);
        if (archived)
        {
            var saved = (await agents.LoadAsync(default)).Agents.Single(candidate => candidate.Draft.Id == root.Id);
            var archivedPin = saved.Subagents[0];
            Assert.Equal((AgentSubagentStatus.NeedsReview, true), (archivedPin.Status, archivedPin.Unavailable));
        }
    }

    [PostgresFact]
    public async Task SavingAPrivateAgentCannotPinAnotherOwnersChild()
    {
        // Arrange
        await using var database = await postgres.CreateAgentsMigratedAsync();
        var factory = database.CreateAgentsContextFactory();
        var fixture = await PinnedAgentAsync(factory);
        var other = await ResolveOwnerAsync(factory, "bob");
        await using var services = fixture.Services;
        await using var scope = await services.OpenUserAsync(fixture.Owner);
        await using var otherScope = await services.OpenUserAsync(other);
        var child = await SavePrivateAsync(scope.Agents.PrivateAgents, "Child", "Pinned child instructions.");
        var draft = new PrivateAgentDraft(null, null, "Foreign", "Delegate.", []) { Subagents = [Pin("read_child", child)] };

        // Act
        var error = await Record.ExceptionAsync(() => otherScope.Agents.PrivateAgents.SaveAsync(draft, default));

        // Assert
        Assert.IsType<PrivateAgentException>(error);
        Assert.Empty((await otherScope.Agents.PrivateAgents.LoadAsync(default)).Agents);
    }

    [PostgresTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task RetryRejectsAChangedRootOrAnArchivedChild(bool archiveChild, bool checkForWork)
    {
        // Arrange
        await using var database = await postgres.CreateAgentsMigratedAsync();
        var fixture = await PinnedAgentAsync(database.CreateAgentsContextFactory());
        await using var services = fixture.Services;
        await using var scope = await services.OpenUserAsync(fixture.Owner);
        var agents = scope.Agents.PrivateAgents;
        var (child, root) = await fixture.SaveTreeAsync(scope);
        fixture.Agent.Respond = _ => Task.FromResult(new string('x', MaxOutputLength + 1));
        var run = await agents.StartAsync(root.Id!.Value, root.Revision!.Value, true, default);
        using var worker = ActivatorUtilities.CreateInstance<JobWorker>(services);
        var ran = await worker.ClaimAndRunAsync(default);
        var schedules = scope.Agents.Schedules;
        if (archiveChild)
        {
            await schedules.SaveAsync(new(null, null, $"private:{root.Id!.Value:N}", "* * * * *", "UTC",
                new Dictionary<string, string>()), default);
            var draft = (await schedules.LoadAsync(default)).Schedules.Single().Draft;
            await schedules.EnableAsync(draft.Id!.Value, draft.Revision!.Value, true, default);
            await agents.ArchiveAsync(child.Id!.Value, child.Revision!.Value, default);
        }
        else
        {
            await agents.SaveAsync(root with { Instructions = "Revised instructions." }, default);
        }
        var setupRetry = checkForWork ? await scope.Jobs.RetryAsync(run.ToString(), default) : null;

        // Act
        object? outcome = checkForWork
            ? await worker.ClaimAndRunAsync(default)
            : await scope.Jobs.RetryAsync(run.ToString(), default);

        // Assert
        Assert.True(ran);
        if (checkForWork)
        {
            Assert.Null(setupRetry);
            Assert.False(Assert.IsType<bool>(outcome));
        }
        else
        {
            Assert.Null(outcome);
        }
        Assert.Equal(WorkItemStatus.Failed, (await scope.Agents.History.ReadAsync(run, default))!.Run.Status);
        Assert.Single((await scope.Agents.History.ListAsync(null, default)).Runs);
        if (archiveChild)
        {
            Assert.False(Assert.Single((await schedules.LoadAsync(default)).Schedules).Enabled);
        }
    }

    private static async Task<PinnedAgentFixture> PinnedAgentAsync(IDbContextFactory<TayOsDbContext> factory)
    {
        var owner = await ResolveOwnerAsync(factory, "alice");
        var target = new AgentFeedResource(Guid.NewGuid());
        var agent = new FakeAgent();
        var builtIn = new BuiltInAgentDefinition("test.subagent", "v1", "Built-in", "Read a feed.", "Pinned built-in instructions.",
            [new(TestAgentTools.Feed, true)]);
        return new(owner, target, agent, builtIn, BuildServices(factory, agent, new(owner, target), configure: builder => builder.TayOs
            .AddBuiltInAgent(builtIn).AddBuiltInAgent(builtIn with { Version = "v2" })
            .AddBuiltInAgent(builtIn with { Version = "canary" })));
    }

    private sealed record PinnedAgentFixture(Guid Owner, AgentFeedResource Target, FakeAgent Agent, BuiltInAgentDefinition BuiltIn,
        ServiceProvider Services)
    {
        public async Task<(PrivateAgentDraft Child, PrivateAgentDraft Root)> SaveTreeAsync(ITayOsUser user)
        {
            var agents = user.Agents.PrivateAgents;
            var child = await SavePrivateAsync(agents, "Child", "Pinned child instructions.");
            var card = (await user.Agents.BuiltIn.LoadAsync(default)).Agents.Single(candidate =>
                candidate.Id == BuiltIn.Id && candidate.Version == BuiltIn.Version);
            var sharedPin = new AgentSubagentDraft("shared", "Summarize the selected feed.", BuiltIn.Id, BuiltIn.Version)
            {
                BuiltInFingerprint = card.Fingerprint,
                Sources = new Dictionary<string, string> { [TestAgentTools.Feed] = Target.FeedId.ToString() }
            };
            var root = await SavePrivateAsync(agents, "Root", "Delegate.", Pin("read_child", child), sharedPin);
            return (child, root);
        }
    }

    private static async Task<PrivateAgentDraft> SavePrivateAsync(IPrivateAgents agents, string title, string instructions,
        params AgentSubagentDraft[] pins)
    {
        await agents.SaveAsync(new(null, null, title, instructions, []) { Subagents = pins }, default);
        return (await agents.LoadAsync(default)).Agents.Single(agent => agent.Draft.Title == title).Draft;
    }

    private static AgentSubagentDraft Pin(string name, PrivateAgentDraft target) =>
        new(name, "Delegate a focused task.", $"private:{target.Id!.Value:N}",
            target.Revision!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
}
