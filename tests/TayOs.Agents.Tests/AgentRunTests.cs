using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Data;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Testing.Plugin;
using TayOs.Tests.Infrastructure;
using Xunit;
using AIAgent = Microsoft.Agents.AI.AIAgent;

namespace TayOs.Tests;

[Collection(AppHostCollection.Name)]
public sealed partial class AgentRunTests(PostgresFixture postgres)
{
    [PostgresFact]
    public async Task ReplayAndLeaseRecoveryKeepTheFirstSnapshotAndPublishOnlyTheCurrentAttempt()
    {
        await using var database = await postgres.CreateAgentsMigratedAsync();
        var factory = database.CreateAgentsContextFactory();
        var users = new AppUserStore(factory, TimeProvider.System);
        var alice = await users.ResolveAsync("https://login.example.test", "alice", null, default);
        var bob = await users.ResolveAsync("https://login.example.test", "bob", null, default);
        var feed = new AgentFeedTarget(Guid.NewGuid());
        var access = new ToolAccess(alice, feed);
        var agent = new FakeAgent();
        await using var services = BuildServices(factory, agent, access);
        await using var aliceScope = await services.CreateUserScopeAsync(alice);
        await using var bobScope = await services.CreateUserScopeAsync(bob);
        var aliceUser = aliceScope.ServiceProvider.GetRequiredService<ITayOsUser>();
        var bobUser = bobScope.ServiceProvider.GetRequiredService<ITayOsUser>();
        var runs = UserAgents.Of(aliceUser).Runs;
        var otherRuns = UserAgents.Of(bobUser).Runs;
        var jobs = aliceScope.ServiceProvider.GetRequiredService<IAgentOrchestratorService>();
        var otherJobs = bobScope.ServiceProvider.GetRequiredService<IAgentOrchestratorService>();
        var definition = new AgentDefinitionSnapshot("test.agent", "v1", "Private configuration.", [new("test.feed", feed)]);
        var id = await runs.StartAsync("first", definition, AgentRunTrigger.Manual, true, default);
        Assert.Equal(id, await runs.StartAsync("first", definition with { Revision = "v2", Tools = [] },
            AgentRunTrigger.Manual, true, default));
        Assert.Null(await otherRuns.GetAsync(id, default));
        Assert.False(await otherJobs.CancelAsync(id.ToString()));

        await using var db = new OwnerContexts(factory).CreateDbContext(alice);
        var row = await db.Jobs.AsNoTracking().SingleAsync();
        using var payload = JsonDocument.Parse(row.Payload);
        Assert.Equal("SnapshotId", Assert.Single(payload.RootElement.EnumerateObject()).Name);
        Assert.NotNull(row.ProtectedInput);
        Assert.DoesNotContain(definition.Instructions, row.ProtectedInput);
        Assert.DoesNotContain(feed.FeedId.ToString(), row.ProtectedInput);

        await using var system = await services.GetRequiredService<IServiceScopeFactory>().CreateSystemScopeAsync();
        var claims = system.ServiceProvider.GetRequiredService<IJobClaimStore>();
        var leases = system.ServiceProvider.GetRequiredService<IJobLeaseStore>();
        var stale = Assert.IsType<JobSnapshot>(await claims.ClaimAsync(default));
        await db.Database.ExecuteSqlAsync($"""UPDATE jobs.jobs SET "LeaseUntil" = clock_timestamp() - interval '1 minute' WHERE "Id" = {id}""");

        using var worker = ActivatorUtilities.CreateInstance<JobWorker>(services);
        Assert.True(await worker.ClaimAndRunAsync(default));
        Assert.False(await leases.FinishAsync(stale, WorkItemStatus.Completed, "Stale attempt.", null,
            new JobResult([new("stale", "Stale", "Stale")], [], 1, 0), TimeSpan.Zero, default));
        Assert.False(await worker.ClaimAndRunAsync(default));

        var state = (await runs.GetAsync(id, default))!;
        Assert.Equal(("v1", AgentRunTrigger.Manual, WorkItemStatus.Completed), (state.Revision, state.Trigger, state.Status));
        Assert.True(state.CreatedAt <= state.StartedAt && state.StartedAt <= state.CompletedAt && state.StartedAt <= state.UpdatedAt);
        Assert.Equal(2, (await db.Jobs.AsNoTracking().SingleAsync()).Attempts);
        Assert.Equal("Synthetic result.", Assert.Single((await jobs.GetByIdAsync(id.ToString()))!.Summaries).Value);
        var request = Assert.Single(agent.Requests);
        Assert.Equal(alice, request.Owner);
        Assert.EndsWith(definition.Instructions, request.Request.Instructions);
        Assert.Equal("test_feed", Assert.Single(request.Request.Tools).Name);
        Assert.Empty((await aliceUser.Agents.History
            .ReadAsync(id, default))!.Result!.Sources);
        Assert.NotEmpty(access.Resolutions);
        Assert.All(access.Resolutions, resolution => Assert.Equal((alice, feed), resolution));
    }

    [PostgresTheory]
    [InlineData("disabled", WorkItemStatus.Failed, "agent_inference_disabled")]
    [InlineData("entitlement", WorkItemStatus.Failed, "copilot_entitlement")]
    [InlineData("revoked", WorkItemStatus.Failed, "agent_target_access")]
    [InlineData("oversized", WorkItemStatus.Failed, "invalid_ai_output")]
    [InlineData("cancelled", WorkItemStatus.Cancelled, null)]
    [InlineData("transient", WorkItemStatus.Queued, "copilot_rate_limited")]
    public async Task WorkerDoesNotPublishFailedOrCancelledOutput(string scenario, WorkItemStatus status, string? error)
    {
        await using var database = await postgres.CreateAgentsMigratedAsync();
        var factory = database.CreateAgentsContextFactory();
        var owner = await new AppUserStore(factory, TimeProvider.System)
            .ResolveAsync("https://login.example.test", "owner", null, default);
        var feed = new AgentFeedTarget(Guid.NewGuid());
        var access = new ToolAccess(owner, feed);
        var agent = new FakeAgent
        {
            Failure = scenario switch
            {
                "entitlement" => CopilotFailure.Entitlement,
                "transient" => CopilotFailure.RateLimited,
                _ => null
            }
        };
        await using var services = BuildServices(factory, agent, access, allowHostedInference: scenario != "disabled");
        await using var scope = await services.CreateUserScopeAsync(owner);
        var runs = UserAgents.Of(scope.ServiceProvider.GetRequiredService<ITayOsUser>()).Runs;
        var jobs = scope.ServiceProvider.GetRequiredService<IAgentOrchestratorService>();
        var id = await runs.StartAsync("scenario", new("test.agent", "v1", "Summarize the selected feed.",
            [new("test.feed", feed)]), AgentRunTrigger.EntryPoint, true, default);
        agent.Respond = async _ =>
        {
            switch (scenario)
            {
                case "revoked":
                    access.Revision = null;
                    break;
                case "oversized":
                    return new string('x', AgentRunJobHandler.MaxOutputLength + 1);
                case "cancelled":
                    Assert.True(await jobs.CancelAsync(id.ToString()));
                    break;
            }
            return "Do not publish.";
        };

        using var worker = ActivatorUtilities.CreateInstance<JobWorker>(services);
        Assert.True(await worker.ClaimAndRunAsync(default));
        var state = (await runs.GetAsync(id, default))!;
        Assert.Equal((status, error), (state.Status, state.Error));
        Assert.Empty((await jobs.GetByIdAsync(id.ToString()))!.Summaries);
        Assert.Equal(scenario == "disabled" ? 0 : 1, agent.Requests.Count);

        if (scenario == "transient")
        {
            access.Revision = Guid.NewGuid();
            await using var db = factory.CreateDbContext();
            await db.Database.ExecuteSqlAsync($"""UPDATE jobs.jobs SET "AvailableAt" = clock_timestamp() WHERE "Id" = {id}""");
            Assert.True(await worker.ClaimAndRunAsync(default));
            Assert.Equal("agent_target_access", (await runs.GetAsync(id, default))!.Error);
            Assert.Single(agent.Requests);
        }
    }

    [PostgresFact]
    public async Task PrivateAgentCopiesAreOwnerScopedRevisionedAndFencedAtAdmission()
    {
        await using var database = await postgres.CreateAgentsMigratedAsync();
        var factory = database.CreateAgentsContextFactory();
        var users = new AppUserStore(factory, TimeProvider.System);
        var alice = await users.ResolveAsync("https://login.example.test", "alice", null, default);
        var bob = await users.ResolveAsync("https://login.example.test", "bob", null, default);
        var target = new AgentFeedTarget(Guid.NewGuid());
        var access = new ToolAccess(alice, target);
        var agent = new FakeAgent();
        var builtIn = new BuiltInAgentDefinition("test.read", "1", "Read feed", "Synthetic agent.", "Original instructions.",
            [new(TestAgentTools.Feed, true), new(TestAgentTools.Mail, false)]);
        await using var services = BuildServices(factory, agent, access, configure: builder => builder.TayOs.AddBuiltInAgent(builtIn));
        await using var aliceScope = await services.CreateUserScopeAsync(alice);
        await using var bobScope = await services.CreateUserScopeAsync(bob);
        var owner = aliceScope.ServiceProvider;
        var other = bobScope.ServiceProvider;
        var aliceUser = owner.GetRequiredService<ITayOsUser>();
        var bobUser = other.GetRequiredService<ITayOsUser>();
        var agents = aliceUser.Agents.PrivateAgents;
        var otherAgents = bobUser.Agents.PrivateAgents;
        var aliceAgents = UserAgents.Of(aliceUser);
        var queue = aliceAgents.Runs;

        var page = await agents.LoadAsync(default);
        var tool = page.Tools.Single(tool => tool.Id == TestAgentTools.Feed);
        Assert.Equal("Public feed", tool.Scope);
        var source = Assert.Single(tool.Options).Value;
        Assert.Empty((await otherAgents.LoadAsync(default)).Tools.Single(choice => choice.Id == TestAgentTools.Feed).Options);
        var copy = await agents.PrepareCopyAsync(new(builtIn.Id, builtIn.Version,
            new Dictionary<string, string> { [tool.Id] = source }), default);
        Assert.Equal(builtIn.Instructions, copy.Instructions);
        Assert.Equal(new PrivateAgentToolDraft(TestAgentTools.Mail, false, null), copy.Tools[1]);
        await Assert.ThrowsAsync<PrivateAgentException>(() => agents.SaveAsync(copy with { Instructions = new('x', 16_001) }, default));
        await Assert.ThrowsAsync<PrivateAgentException>(() => agents.SaveAsync(copy with
        {
            Tools = [new(TestAgentTools.Feed, true, Guid.NewGuid().ToString())]
        }, default));
        await agents.SaveAsync(copy, default);
        var saved = Assert.Single((await agents.LoadAsync(default)).Agents).Draft;
        var id = saved.Id!.Value;
        Assert.Empty((await otherAgents.LoadAsync(default)).Agents);
        await Assert.ThrowsAsync<PrivateAgentException>(() => otherAgents.SaveAsync(saved with { Tools = [] }, default));
        await Assert.ThrowsAsync<PrivateAgentException>(() => otherAgents.ArchiveAsync(id, 1, default));
        await Assert.ThrowsAsync<PrivateAgentException>(() => otherAgents.StartAsync(id, 1, true, default));

        var original = await aliceAgents.PrivateStore.ReadForStartAsync(id, default);
        var foreign = await Assert.ThrowsAsync<JobFailedException>(() => UserAgents.Of(bobUser).Runs.StartAsync(
            "foreign", original, AgentRunTrigger.Manual, true, default));
        Assert.Equal("agent_definition_unavailable", foreign.ErrorCode);
        var first = await agents.StartAsync(id, 1, true, default);
        await agents.SaveAsync(saved with { Title = "Private title", Instructions = "New private instructions." }, default);
        await Assert.ThrowsAsync<PrivateAgentException>(() => agents.SaveAsync(saved, default));
        await Assert.ThrowsAsync<PrivateAgentException>(() => agents.ArchiveAsync(id, 1, default));
        await Assert.ThrowsAsync<PrivateAgentException>(() => agents.StartAsync(id, 1, true, default));
        var stale = await Assert.ThrowsAsync<JobFailedException>(() => queue.StartAsync(
            "stale", original, AgentRunTrigger.Manual, true, default));
        Assert.Equal("agent_definition_stale", stale.ErrorCode);
        var current = await aliceAgents.PrivateStore.ReadForStartAsync(id, default);
        var tampered = await Assert.ThrowsAsync<JobFailedException>(() => queue.StartAsync(
            "tampered", current with { Instructions = "Unapproved instructions." }, AgentRunTrigger.Manual, true, default));
        Assert.Equal("agent_definition_stale", tampered.ErrorCode);
        await using (var withoutOptionalTool = BuildServices(factory, agent, access, configure: builder =>
        {
            builder.Services.AddSingleton(services.GetRequiredService<IDataProtectionProvider>());
            builder.Services.Remove(builder.Services.Single(service =>
                service.ServiceType == typeof(AgentToolRegistration) && Equals(service.ServiceKey, TestAgentTools.Mail)));
        }))
        {
            await using var missingScope = await withoutOptionalTool.CreateUserScopeAsync(alice);
            var missingTool = await missingScope.ServiceProvider.GetRequiredService<ITayOsUser>().Agents.PrivateAgents.LoadAsync(default);
            Assert.DoesNotContain(missingTool.Tools, tool => tool.Id == TestAgentTools.Mail);
            Assert.Empty(Assert.Single(missingTool.Agents).UnavailableTools);
        }
        var second = await agents.StartAsync(id, 2, true, default);
        var revoked = await agents.StartAsync(id, 2, true, default);
        var approved = await queue.AuthorizeAsync(current, default);
        access.Revision = null;
        Assert.Equal([TestAgentTools.Feed], Assert.Single((await agents.LoadAsync(default)).Agents).UnavailableTools);
        access.Revision = approved.Sources[0].Revision.Grant;
        await agents.ArchiveAsync(id, 2, default);
        Assert.True(Assert.Single((await agents.LoadAsync(default)).Agents).Archived);
        await Assert.ThrowsAsync<PrivateAgentException>(() => agents.StartAsync(id, 2, true, default));
        var cron = await Assert.ThrowsAsync<JobFailedException>(() => queue.StartAsync(
            "cron", current, AgentRunTrigger.Cron, true, default, approved));
        Assert.Equal("agent_definition_unavailable", cron.ErrorCode);
        Assert.Equal(builtIn, other.GetRequiredService<BuiltInAgentCatalog>().Get(builtIn.Id, builtIn.Version));
        await using var db = new OwnerContexts(factory).CreateDbContext(alice);
        var versions = await db.PrivateAgentRevisions.AsNoTracking().OrderBy(row => row.Version).ToArrayAsync();
        Assert.Equal([1, 2], versions.Select(row => row.Version));
        Assert.DoesNotContain("Original instructions.", versions[0].ProtectedConfiguration);

        using var worker = ActivatorUtilities.CreateInstance<JobWorker>(services);
        Assert.True(await worker.ClaimAndRunAsync(default));
        Assert.True(await worker.ClaimAndRunAsync(default));
        Assert.EndsWith(builtIn.Instructions, agent.Requests[0].Request.Instructions);
        Assert.EndsWith("New private instructions.", agent.Requests[1].Request.Instructions);
        var history = aliceUser.Agents.History;
        Assert.Equal(("Read feed", "1"), Summary((await history.ReadAsync(first, default))!.Run));
        Assert.Equal(("Private title", "2"), Summary((await history.ReadAsync(second, default))!.Run));
        access.Revision = null;
        Assert.True(await worker.ClaimAndRunAsync(default));
        Assert.Equal("agent_target_access", (await queue.GetAsync(revoked, default))!.Error);
        Assert.Equal(2, agent.Requests.Count);
        access.Revision = approved.Sources[0].Revision.Grant;
        Assert.Null(await owner.GetRequiredService<IAgentOrchestratorService>().RetryAsync(revoked.ToString(), default));
        Assert.False(await worker.ClaimAndRunAsync(default));

        static (string?, string?) Summary(AgentRunSummary run) => (run.Definition, run.Revision);
    }

    [PostgresTheory]
    [InlineData("projected")]
    [InlineData("unreadable")]
    [InlineData("fallback")]
    public async Task AnyRegisteredWorkflowKindRunsItsStepAndAppearsInHistory(string projection)
    {
        await using var database = await postgres.CreateAgentsMigratedAsync();
        var factory = database.CreateAgentsContextFactory();
        var owner = await new AppUserStore(factory, TimeProvider.System)
            .ResolveAsync("https://login.example.test", "workflow-owner", null, default);
        var steps = 0;
        var workflow = new AgentWorkflow(new("test.workflow", "1", "Test workflow", "Runs a module step.", "Do the step.", []),
            new JobKind("TestWorkflow"), "test", "Run test workflow", "test_entry_point", "Start from the test entry point.")
        {
            ResultProjector = projection switch
            {
                "projected" => (result, message) => new($"{message} {result.SuccessfulSteps}",
                    [new AgentRunSource("Example", "https://example.test/projected")]) { SourceStatuses = ["Example: Available."] },
                "unreadable" => (_, _) => null,
                _ => null
            }
        };
        await using var services = BuildServices(factory, new FakeAgent(), new ToolAccess(owner), configure: builder =>
        {
            builder.Services.AddSingleton<AgentWorkflowStep>(async (_, _, authorize, ct) =>
            {
                await authorize(ct);
                steps++;
                return new JobOutcome(new JobResult([new TabSummary("workflow", "Workflow", "Standard summary.")], [], 1, 0),
                    "Workflow step finished.");
            });
            builder.Services.AddScoped<IJobAdmissionPolicy, TestWorkflowAdmission>();
            builder.TayOs.AddAgentWorkflow(workflow).AddJob<JsonElement, TestWorkflowHandler>(workflow.Kind, replaySafe: true,
                connection: JobConnection.None);
        });
        await using var scope = await services.CreateUserScopeAsync(owner);
        var definition = scope.ServiceProvider.GetRequiredService<BuiltInAgentCatalog>().Snapshot("test.workflow", "1", []);
        var user = scope.ServiceProvider.GetRequiredService<ITayOsUser>();
        var queued = await UserAgents.Of(user).Runs.QueueAsync("workflow-run", definition,
            AgentRunTrigger.EntryPoint, allowHostedInference: true, default);
        using var worker = ActivatorUtilities.CreateInstance<JobWorker>(services);

        Assert.True(await worker.ClaimAndRunAsync(default));

        Assert.Equal(1, steps);
        var detail = (await user.Agents.History.ReadAsync(Guid.Parse(queued.Id), default))!;
        Assert.Equal(("Test workflow", "1", WorkItemStatus.Completed), (detail.Run.Definition, detail.Run.Revision, detail.Run.Status));
        var result = Assert.IsType<AgentRunResult>(detail.Result);
        switch (projection)
        {
            case "projected":
                Assert.Equal("Workflow step finished. 1", result.Text);
                Assert.Equal("https://example.test/projected", Assert.Single(result.Sources).Url);
                Assert.Equal(["Example: Available."], result.SourceStatuses);
                break;
            case "unreadable":
                Assert.Null(result.Text);
                Assert.Empty(result.Sources);
                break;
            default:
                Assert.Equal("Standard summary.", result.Text);
                Assert.Empty(result.Sources);
                break;
        }
    }

    private sealed class TestWorkflowAdmission(AgentWorkflow workflow, IAgentWorkflowRuns runs) : IJobAdmissionPolicy
    {
        public JobKind Kind => workflow.Kind;

        public Task<JobAdmissionDecision> AdmitAsync(ITayOsUser user, TabWorkRequest request, TayOsDbContextBase db, CancellationToken ct) =>
            runs.AdmitAsync(workflow, request, db, ct);
    }

    private sealed class TestWorkflowHandler(AgentWorkflow workflow, IAgentWorkflowRuns runs, AgentWorkflowStep step)
        : IJobHandler<JsonElement>
    {
        public Task<JobOutcome> RunAsync(JsonElement payload, JobContext context, CancellationToken ct) =>
            runs.RunAsync(workflow, payload.GetGuid(), context, step, ct);
    }

    [PostgresFact]
    public async Task HistoryIsOwnerScopedAndKeepsTheLastSuccessThroughFailureAndCancellation()
    {
        await using var database = await postgres.CreateAgentsMigratedAsync();
        var factory = database.CreateAgentsContextFactory();
        var users = new AppUserStore(factory, TimeProvider.System);
        var alice = await users.ResolveAsync("https://login.example.test", "alice", null, default);
        var bob = await users.ResolveAsync("https://login.example.test", "bob", null, default);
        var feed = new AgentFeedTarget(Guid.NewGuid());
        var access = new ToolAccess(alice, feed);
        var agent = new FakeAgent();
        await using var services = BuildServices(factory, agent, access);
        await using var aliceScope = await services.CreateUserScopeAsync(alice);
        await using var bobScope = await services.CreateUserScopeAsync(bob);
        var aliceUser = aliceScope.ServiceProvider.GetRequiredService<ITayOsUser>();
        var runs = UserAgents.Of(aliceUser).Runs;
        var history = aliceUser.Agents.History;
        var otherHistory = bobScope.ServiceProvider.GetRequiredService<ITayOsUser>().Agents.History;
        var definition = new AgentDefinitionSnapshot("briefing", "v1", "Summarize selected sources.", [new("test.feed", feed)]);
        using var worker = ActivatorUtilities.CreateInstance<JobWorker>(services);
        agent.Respond = async request =>
        {
            Assert.True(request.DiscardSessionFiles);
            var result = Assert.IsType<JsonElement>(await Assert.Single(request.Tools).InvokeAsync());
            Assert.Equal("Synthetic excerpt.", result.GetProperty("excerpt").GetString());
            await Assert.Single(request.Tools).InvokeAsync();
            return "The good result.";
        };

        var success = await runs.StartAsync("good", definition, AgentRunTrigger.Manual, true, default);
        Assert.True(await worker.ClaimAndRunAsync(default));
        Assert.False(await history.CancelAsync(success, default));
        var succeeded = (await history.ReadAsync(success, default))!;
        Assert.Equal(("v1", "Manual", WorkItemStatus.Completed), (succeeded.Run.Revision, succeeded.Run.Trigger, succeeded.Run.Status));
        Assert.Equal(new AgentRunSource($"Feed: {feed.FeedId}"), Assert.Single(succeeded.Result!.Sources));

        agent.Respond = _ => Task.FromResult("A different definition's result.");
        await runs.StartAsync("other-definition", definition with { Id = "other", Tools = [] }, AgentRunTrigger.Manual, true, default);
        Assert.True(await worker.ClaimAndRunAsync(default));

        var scheduled = definition with { Revision = "v2" };
        var approval = await runs.AuthorizeAsync(scheduled, default);
        var failed = await runs.StartAsync("failed", scheduled, AgentRunTrigger.Manual, true, default, approval);
        access.Revision = null;
        Assert.True(await worker.ClaimAndRunAsync(default));
        var failure = (await history.ReadAsync(failed, default))!;
        Assert.Equal(("v2", "Manual", WorkItemStatus.Failed), (failure.Run.Revision, failure.Run.Trigger, failure.Run.Status));
        Assert.Contains("Check the source and its permissions", failure.Run.Message);
        Assert.Null(failure.Result);
        Assert.Equal(("v1", "The good result."), (failure.LastSuccessful!.Revision, failure.LastSuccessful.Text));

        access.Revision = Guid.NewGuid();
        var cancelled = await runs.StartAsync("cancelled", definition with { Revision = "v3" }, AgentRunTrigger.Manual, true, default);
        Assert.Equal(cancelled, (await history.ListAsync(null, default)).Runs[0].Id);
        Assert.Equal(WorkItemStatus.Queued, (await history.ReadAsync(cancelled, default))!.Run.Status);
        Assert.Empty((await otherHistory.ListAsync(null, default)).Runs);
        Assert.Null(await otherHistory.ReadAsync(success, default));
        Assert.False(await otherHistory.CancelAsync(cancelled, default));

        var toolStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var toolStopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        access.Read = async ct =>
        {
            Interlocked.Increment(ref calls);
            toolStarted.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return "Must never be returned.";
        };
        agent.Respond = async request =>
        {
            var tool = Assert.Single(request.Tools);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tool.InvokeAsync().AsTask());
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tool.InvokeAsync().AsTask());
            toolStopped.SetResult();
            return "Must not replace the last successful result.";
        };

        var execution = worker.ClaimAndRunAsync(default);
        await toolStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(WorkItemStatus.Running, (await history.ReadAsync(cancelled, default))!.Run.Status);
        Assert.False(await otherHistory.CancelAsync(cancelled, default));
        Assert.True(await history.CancelAsync(cancelled, default));
        await toolStopped.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(await execution.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(1, calls);
        var stopped = (await history.ReadAsync(cancelled, default))!;
        Assert.Equal(WorkItemStatus.Cancelled, stopped.Run.Status);
        Assert.Null(stopped.Result);
        Assert.Equal("The good result.", stopped.LastSuccessful!.Text);

        await using var db = new OwnerContexts(factory).CreateDbContext(alice);
        Assert.Contains(success, await db.CopilotSessions.AsNoTracking().Select(session => session.JobId).ToListAsync());
        await using (var otherDb = new OwnerContexts(factory).CreateDbContext(bob))
        {
            Assert.False(await otherDb.CopilotSessions.AnyAsync());
        }
        Assert.Null((await db.Jobs.AsNoTracking().SingleAsync(job => job.Id == cancelled)).Result);
    }

    [PostgresFact]
    public async Task RetentionAndOwnerDeletionRemoveRunDataWithoutRemovingOtherOwnersWork()
    {
        await using var database = await postgres.CreateAgentsMigratedAsync();
        var factory = database.CreateAgentsContextFactory();
        var users = new AppUserStore(factory, TimeProvider.System);
        var alice = await users.ResolveAsync("https://login.example.test", "alice", null, default);
        var bob = await users.ResolveAsync("https://login.example.test", "bob", null, default);
        var agent = new FakeAgent();
        await using var services = BuildServices(factory, agent, new(alice, new AgentFeedTarget(Guid.NewGuid())));
        await using var aliceScope = await services.CreateUserScopeAsync(alice);
        await using var bobScope = await services.CreateUserScopeAsync(bob);
        var aliceUser = aliceScope.ServiceProvider.GetRequiredService<ITayOsUser>();
        var bobUser = bobScope.ServiceProvider.GetRequiredService<ITayOsUser>();
        var runs = UserAgents.Of(aliceUser).Runs;
        var history = aliceUser.Agents.History;
        var bobHistory = bobUser.Agents.History;
        var definition = new AgentDefinitionSnapshot("briefing", "v1", "Generate a result.", []);
        var completed = await runs.StartAsync("completed", definition, AgentRunTrigger.Manual, true, default);
        using var worker = ActivatorUtilities.CreateInstance<JobWorker>(services);
        var queued = await runs.StartAsync("queued", definition, AgentRunTrigger.Manual, true, default);
        Assert.Null((await history.ReadAsync(queued, default))!.LastSuccessful);
        Assert.True(await worker.ClaimAndRunAsync(default));
        var retained = (await history.ReadAsync(completed, default))!;
        var clock = new FakeTimeProvider(retained.Run.CompletedAt!.Value.AddDays(30).AddSeconds(-1));
        var jobLifecycle = aliceScope.ServiceProvider.GetRequiredService<IJobLifecycleStore>();
        var retention = new DatabaseRetentionStore(factory, clock, jobLifecycle);
        await retention.PruneAsync(default);
        Assert.Equal("Synthetic result.", (await history.ReadAsync(completed, default))!.Result!.Text);
        Assert.Equal("Synthetic result.", (await history.ReadAsync(queued, default))!.LastSuccessful!.Text);

        var otherRuns = UserAgents.Of(bobUser).Runs;
        var approval = await otherRuns.AuthorizeAsync(definition, default);
        var other = await otherRuns.StartAsync("queued", definition, AgentRunTrigger.Manual, true, default, approval);
        clock.Advance(TimeSpan.FromSeconds(1));
        await retention.PruneAsync(default);
        Assert.Null(await history.ReadAsync(completed, default));
        Assert.Null((await history.ReadAsync(queued, default))!.LastSuccessful);
        Assert.Equal(queued, Assert.Single((await history.ListAsync(null, default)).Runs).Id);

        var recent = await runs.StartAsync("recent", definition, AgentRunTrigger.Manual, true, default);
        Assert.True(await worker.ClaimAndRunAsync(default));
        Assert.True(await worker.ClaimAndRunAsync(default));
        Assert.True(await worker.ClaimAndRunAsync(default));
        Assert.NotNull((await history.ReadAsync(recent, default))!.Result);
        await using var db = new OwnerContexts(factory).CreateDbContext(alice);
        db.Owners.Remove(await db.Owners.SingleAsync());
        await db.SaveChangesAsync();
        Assert.Empty((await history.ListAsync(null, default)).Runs);
        Assert.Equal(other, Assert.Single((await bobHistory.ListAsync(null, default)).Runs).Id);
    }

    private static ServiceProvider BuildServices(IDbContextFactory<TayOsDbContext> factory, FakeAgent agent, ToolAccess access,
        bool allowHostedInference = true, Action<HostApplicationBuilder>? configure = null)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        var services = builder.Services;
        services.AddLogging();
        services.AddOwnerChanges();
        services.AddTaylorOsExecutionScopes();
        builder.TayOs.AddSystemDbContextFactory();
        services.AddSingleton<ITransientFailureDetector, TransientDatabaseFailureDetector>();
        services.AddSingleton(factory);
        var protection = new EphemeralDataProtectionProvider();
        services.AddSingleton<IDataProtectionProvider>(protection);
        services.AddSingleton(new ProtectedCache(protection));
        services.AddScoped<IUserDbContextFactory, UserDbContextFactory>();
        services.AddSingleton<IAgentFactory>(agent);
        builder.TayOs.AddUserCopilot().AllowFakeProviders();
        services.AddTayOsUserHost();
        services.AddSingleton<ITestAgentReadSource>(access);
        builder.TayOs.AddTestAgentTools();
        services.AddTayOsCopilotSessions();
        services.AddJobSystemStore();
        services.AddSingleton<ISharedCache, PassThroughSharedCache>();
        builder.TayOs.AddJobs().AddAgentRuns().AddUserPresence<OwnerAgentWork, OwnerAgentWorkLink>();
        services.Configure<AgentRunOptions>(options => options.AllowHostedInference = allowHostedInference);
        configure?.Invoke(builder);
        services.AddJobTestUser();
        return services.BuildServiceProvider();
    }

    private sealed class FakeAgent : IAgentFactory
    {
        public List<(Guid Owner, AgentRequest Request)> Requests { get; } = [];
        public List<string> Prompts { get; } = [];
        public Func<AgentRequest, Task<string>> Respond { get; set; } = _ => Task.FromResult("Synthetic result.");
        public CopilotFailure? Failure { get; init; }

        public ValueTask<AIAgent> CreateAsync(Guid ownerId, AgentRequest request, CancellationToken cancellationToken)
        {
            Requests.Add((ownerId, request));
            if (Failure is { } failure)
            {
                throw new CopilotServiceException(failure);
            }
            return ValueTask.FromResult<AIAgent>(new CopilotAgent(request.Name,
                async (prompt, _) =>
                {
                    Prompts.Add(prompt);
                    return new CopilotTurn(await Respond(request), false);
                }, new CopilotSessionErrors()));
        }
    }

    private sealed class ToolAccess(Guid ownerId, params AgentRunTarget[] targets) : ITestAgentReadSource
    {
        public Guid? Revision { get; set; } = Guid.NewGuid();
        public List<(Guid Owner, AgentRunTarget Target)> Resolutions { get; } = [];
        public Func<CancellationToken, Task<string>> Read { get; set; } = _ => Task.FromResult("Synthetic excerpt.");

        public Task<string> ReadAsync(Guid owner, AgentToolResource resource, CancellationToken ct) => Read(ct);

        public IReadOnlyList<AgentToolScopeOption> List(Guid owner, Type resourceType)
        {
            return owner == ownerId ? [.. targets.Where(target => AgentTargetValues.Resource(target)?.GetType() == resourceType)
                .Select(target => new AgentToolScopeOption(AgentTargetValues.Value(target), "Synthetic source"))] : [];
        }

        public Task<Guid?> ReadRevisionAsync(Guid owner, AgentToolResource resource, CancellationToken ct)
        {
            var selected = targets.FirstOrDefault(target => AgentTargetValues.Resource(target) == resource);
            if (selected is not null)
            {
                Resolutions.Add((owner, selected));
            }
            return Task.FromResult(owner == ownerId && selected is not null ? Revision : null);
        }
    }
}
