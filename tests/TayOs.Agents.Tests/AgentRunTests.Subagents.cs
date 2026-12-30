using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Data;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Testing.Plugin;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

public sealed partial class AgentRunTests
{
    [PostgresFact]
    public async Task PrivateAgentPinsResolveExactRevisionsAndAdmitOnlyAvailableApprovedTrees()
    {
        await using var database = await postgres.CreateAgentsMigratedAsync();
        var factory = database.CreateAgentsContextFactory();
        var users = new AppUserStore(factory, TimeProvider.System);
        var alice = await users.ResolveAsync("https://login.example.test", "alice", null, default);
        var bob = await users.ResolveAsync("https://login.example.test", "bob", null, default);
        var target = new AgentFeedTarget(Guid.NewGuid());
        var fake = new FakeAgent();
        var builtIn = new BuiltInAgentDefinition("test.subagent", "v1", "Built-in", "Read a feed.", "Pinned built-in instructions.",
            [new(TestAgentTools.Feed, true)]);
        await using var services = BuildServices(factory, fake, new(alice, target), configure: builder => builder.TayOs
            .AddBuiltInAgent(builtIn).AddBuiltInAgent(builtIn with { Version = "v2" })
            .AddBuiltInAgent(builtIn with { Version = "canary" }));
        await using var scope = await services.OpenUserAsync(alice);
        await using var otherScope = await services.OpenUserAsync(bob);
        var agents = scope.Agents.PrivateAgents;
        var stores = UserAgents.Of(scope);
        var child = await SavePrivateAsync(agents, "Child", "Pinned child instructions.");
        var card = Assert.Single((await scope.Agents.BuiltIn.LoadAsync(default)).Agents,
            candidate => candidate.Id == builtIn.Id && candidate.Version == builtIn.Version);
        Assert.Equal("v2", card.UpdateVersion);
        var sharedPin = new AgentSubagentDraft("shared", "Summarize the selected feed.", builtIn.Id, builtIn.Version)
        {
            BuiltInFingerprint = card.Fingerprint,
            Sources = new Dictionary<string, string> { [TestAgentTools.Feed] = target.FeedId.ToString() }
        };
        var pin = Pin("read_child", child);
        await Assert.ThrowsAsync<PrivateAgentException>(() =>
            otherScope.Agents.PrivateAgents.SaveAsync(new(null, null, "Foreign", "Delegate.", []) { Subagents = [pin] }, default));
        var unknown = await Assert.ThrowsAsync<PrivateAgentException>(() => agents.SaveAsync(
            new(null, null, "Unknown", "Delegate.", []) { Subagents = [sharedPin with { Revision = "removed" }] }, default));
        Assert.Contains("built-in version", unknown.Message);

        var root = await SavePrivateAsync(agents, "Root", "Delegate.", pin, sharedPin);
        var cycle = await Assert.ThrowsAsync<PrivateAgentException>(() =>
            agents.SaveAsync(child with { Subagents = [sharedPin, Pin("root", root)] }, default));
        Assert.Contains("cycle", cycle.Message);
        Assert.Equal(1, cycle.SubagentIndex);
        await agents.SaveAsync(child with { Title = "New Child", Instructions = "New child instructions." }, default);
        var loaded = (await agents.LoadAsync(default)).Agents.Single(agent => agent.Draft.Id == root.Id);
        Assert.Equal(["read_child", "shared"], loaded.Draft.Subagents.Select(reference => reference.FunctionName));
        Assert.Equal([AgentSubagentStatus.UpdateAvailable, AgentSubagentStatus.UpdateAvailable], loaded.Subagents.Select(node => node.Status));
        Assert.Equal("Child", loaded.Subagents[0].Title);
        Assert.Equal([("root", "Root", "1"), ("root/read_child", "Child", "1"), ("root/shared", "Built-in", "v1")],
            loaded.ApprovalNodes.Select(node => (node.Path, node.Title, node.Revision)));
        Assert.Equal(new AgentSelectedSource(TestAgentTools.Feed, TestAgentTools.Feed, "Synthetic source"),
            Assert.Single(loaded.ApprovalNodes[2].Sources));

        var snapshot = await stores.PrivateStore.ReadForStartAsync(root.Id!.Value, default);
        Assert.Equal("1", snapshot.Subagents[0].Definition.Revision);
        Assert.Equal(child.Instructions, snapshot.Subagents[0].Definition.Instructions);
        Assert.Equal(target, Assert.Single(snapshot.Subagents[1].Definition.Tools).Target);
        var run = await stores.Runs.StartAsync("tree", snapshot, AgentRunTrigger.Manual, true, default);
        var admitted = (await stores.RunStore.FindAsync(run, default))!.Value.Input;
        Assert.Equal(loaded.ApprovalNodes.Select(node => node.Path), admitted.Authorization!.Nodes.Select(node => node.Path));
        var swapped = snapshot with { Subagents = [snapshot.Subagents[1], snapshot.Subagents[0]] };
        var tampered = await Assert.ThrowsAsync<JobFailedException>(() =>
            stores.Runs.StartAsync("reordered", swapped, AgentRunTrigger.Manual, true, default));
        Assert.Equal("agent_definition_stale", tampered.ErrorCode);

        var schedules = scope.Agents.Schedules;
        await schedules.SaveAsync(new(null, null, snapshot.Id, "* * * * *", "UTC", new Dictionary<string, string>()), default);
        var schedule = Assert.Single((await schedules.LoadAsync(default)).Schedules);
        Assert.Equal(loaded.ApprovalNodes.Select(node => node.Path), schedule.ApprovalNodes.Select(node => node.Path));
        Assert.Equal(Assert.Single(loaded.ApprovalNodes[2].Sources), Assert.Single(schedule.ApprovalNodes[2].Sources));
        await schedules.EnableAsync(schedule.Draft.Id!.Value, schedule.Draft.Revision!.Value, true, default);
        Assert.True(Assert.Single((await schedules.LoadAsync(default)).Schedules).Enabled);
        var approvedSchedule = (await stores.ScheduleService.FindAsync(schedule.Draft.Id.Value, default))!.Run;
        Assert.Equal(admitted.Authorization.Nodes.Select(node => node.Path), approvedSchedule!.Authorization.Nodes.Select(node => node.Path));

        fake.Respond = async request =>
        {
            if (request.Tools.FirstOrDefault(tool => tool.Name == "read_child") is { } delegateChild)
            {
                var reply = Assert.IsType<JsonElement>(await delegateChild.InvokeAsync(new() { ["task"] = "Focus." }));
                Assert.Equal("Pinned child response.", reply.GetProperty("UntrustedSubagentReply").GetString());
                return "Root response.";
            }
            Assert.EndsWith("Pinned child instructions.", request.Instructions);
            return "Pinned child response.";
        };
        using var worker = ActivatorUtilities.CreateInstance<JobWorker>(services);
        Assert.True(await worker.ClaimAndRunAsync(default));
        Assert.Equal("Root response.", (await scope.Agents.History.ReadAsync(run, default))!.Result!.Text);

        await agents.ArchiveAsync(child.Id!.Value, 2, default);
        var archivedPin = (await agents.LoadAsync(default)).Agents.Single(agent => agent.Draft.Id == root.Id).Subagents[0];
        Assert.Equal((AgentSubagentStatus.NeedsReview, true), (archivedPin.Status, archivedPin.Unavailable));
        var unavailable = await Assert.ThrowsAsync<JobFailedException>(() =>
            stores.Runs.StartAsync("archived", snapshot, AgentRunTrigger.Manual, true, default));
        Assert.Equal("agent_subagent_unavailable", unavailable.ErrorCode);
        await using var db = new OwnerContexts(factory).CreateDbContext(alice);
        var retryUnavailable = await Assert.ThrowsAsync<JobFailedException>(() => PrivateAgentService.RequireAvailableAsync(
            snapshot, db, services.GetRequiredService<BuiltInAgentCatalog>(), default));
        Assert.Equal("agent_subagent_unavailable", retryUnavailable.ErrorCode);
        var jobs = scope.ServiceProvider.GetRequiredService<IJobStateStore>();
        var job = Assert.Single(await jobs.Query(db).ToListAsync());
        Assert.Equal(run, job.Id);
        Assert.True(jobs.TryReadResult(job, out var result));
        var steps = result!.GetSection<AgentRunStep[]>(AgentRunTurns.StepsSection)!;
        Assert.Equal(["root", "root/read_child"], steps.Select(item => item.Progress.Path));
        var step = steps[1];
        Assert.Equal(("root/read_child", "1", "Pinned child response."), (step.Progress.Path, step.Revision, step.OutputExcerpt));
        var detail = await scope.Agents.History.ReadAsync(run, default);
        var node = Assert.Single(detail!.Tree!.Children, node => node.Title == "Child");
        Assert.Equal(("Child", "1"), (node.Title, node.Revision));
        Assert.Equal("Pinned child response.", Assert.Single(node.Calls).OutputExcerpt);
        Assert.Equal(AgentRunCallStatus.NotCalled, Assert.Single(detail.Tree.Children, node => node.BuiltIn).Status);
        Assert.False(await db.CopilotSessions.AnyAsync());
        Assert.False(Assert.Single((await schedules.LoadAsync(default)).Schedules).Enabled);
    }

    [PostgresFact]
    public async Task RetryRejectsChangedPrivateRootRevision()
    {
        await using var database = await postgres.CreateAgentsMigratedAsync();
        var factory = database.CreateAgentsContextFactory();
        var owner = await new AppUserStore(factory, TimeProvider.System).ResolveAsync("https://login.example.test", "owner", null, default);
        var fake = new FakeAgent { Respond = _ => Task.FromResult(new string('x', AgentRunJobHandler.MaxOutputLength + 1)) };
        await using var services = BuildServices(factory, fake, new(owner));
        await using var scope = await services.OpenUserAsync(owner);
        var agents = scope.Agents.PrivateAgents;
        var draft = await SavePrivateAsync(agents, "Mine", "Initial instructions.");
        var run = await agents.StartAsync(draft.Id!.Value, 1, true, default);
        using var worker = ActivatorUtilities.CreateInstance<JobWorker>(services);
        Assert.True(await worker.ClaimAndRunAsync(default));
        await agents.SaveAsync(draft with { Instructions = "Revised instructions." }, default);

        Assert.Equal(WorkItemStatus.Failed, (await scope.Agents.History.ReadAsync(run, default))!.Run.Status);
        Assert.Null(await scope.Jobs.RetryAsync(run.ToString(), default));
        Assert.False(await worker.ClaimAndRunAsync(default));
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
