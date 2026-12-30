using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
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
    /// <summary>The longest result a run publishes.</summary>
    private const int MaxOutputLength = 8_000;

    [PostgresFact]
    public async Task ReplayAndLeaseRecoveryKeepTheFirstSnapshotAndPublishOnlyTheCurrentAttempt()
    {
        await using var database = await postgres.CreateAgentsMigratedAsync();
        var factory = database.CreateAgentsContextFactory();
        var users = new AppUserStore(factory, TimeProvider.System);
        var alice = await users.ResolveAsync("https://login.example.test", "alice", null, default);
        var bob = await users.ResolveAsync("https://login.example.test", "bob", null, default);
        var feed = new AgentFeedResource(Guid.NewGuid());
        var otherFeed = new AgentFeedResource(Guid.NewGuid());
        var access = new ToolAccess(alice, feed, otherFeed);
        var agent = new FakeAgent();
        var definition = new BuiltInAgentDefinition("test.agent", "v1", "Test agent", "Synthetic agent.", "Private configuration.",
            [new(TestAgentTools.Feed, true)]);
        await using var services = BuildServices(factory, agent, access, configure: builder => builder.TayOs.AddBuiltInAgent(definition));
        await using var aliceScope = await services.OpenUserAsync(alice);
        await using var bobScope = await services.OpenUserAsync(bob);
        var aliceUser = aliceScope;
        var bobUser = bobScope;
        var jobs = aliceScope.Jobs;
        var otherJobs = bobScope.Jobs;
        var id = await StartBuiltInAsync(aliceUser, definition, feed.FeedId.ToString());
        // Replaying the request ID with a different, still-granted tool target returns the first run
        // and keeps its saved snapshot rather than queuing another or replacing it.
        var replayed = await RequeueAsync(aliceUser, services.GetRequiredService<QueuedRequests>().Last(alice),
            input => input["Definition"]!["Tools"]![0]!["Target"]!["FeedId"] = otherFeed.FeedId.ToString(), replay: true);
        Assert.Equal(id.ToString(), replayed.Id);
        access.Resolutions.Clear();
        Assert.Null(await bobUser.Agents.History.ReadAsync(id, default));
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

        var state = (await aliceUser.Agents.History.ReadAsync(id, default))!.Run;
        Assert.Equal(("v1", "Manual", WorkItemStatus.Completed), (state.Revision, state.Trigger, state.Status));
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
        Assert.All(access.Resolutions, resolution => Assert.Equal((alice, (AgentToolResource)feed), resolution));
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
        var feed = new AgentFeedResource(Guid.NewGuid());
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
        var definition = new BuiltInAgentDefinition("test.agent", "v1", "Test agent", "Synthetic agent.",
            "Summarize the selected feed.", [new(TestAgentTools.Feed, true)]);
        await using var services = BuildServices(factory, agent, access, configure: builder => builder.TayOs.AddBuiltInAgent(definition));
        await using var scope = await services.OpenUserAsync(owner);
        var jobs = scope.Jobs;
        var id = await StartBuiltInAsync(scope, definition, feed.FeedId.ToString());
        if (scenario == "disabled")
        {
            // The operator turns hosted inference off after the run was queued.
            AllowHostedInference(services, false);
        }
        agent.Respond = async _ =>
        {
            switch (scenario)
            {
                case "revoked":
                    access.Revision = null;
                    break;
                case "oversized":
                    return new string('x', MaxOutputLength + 1);
                case "cancelled":
                    Assert.True(await jobs.CancelAsync(id.ToString()));
                    break;
            }
            return "Do not publish.";
        };

        using var worker = ActivatorUtilities.CreateInstance<JobWorker>(services);
        Assert.True(await worker.ClaimAndRunAsync(default));
        var state = (await scope.Agents.History.ReadAsync(id, default))!.Run;
        Assert.Equal((status, error), (state.Status, await ErrorAsync(scope, id)));
        Assert.Empty((await jobs.GetByIdAsync(id.ToString()))!.Summaries);
        Assert.Equal(scenario == "disabled" ? 0 : 1, agent.Requests.Count);

        if (scenario == "transient")
        {
            access.Revision = Guid.NewGuid();
            await using var db = factory.CreateDbContext();
            await db.Database.ExecuteSqlAsync($"""UPDATE jobs.jobs SET "AvailableAt" = clock_timestamp() WHERE "Id" = {id}""");
            Assert.True(await worker.ClaimAndRunAsync(default));
            Assert.Equal("agent_target_access", await ErrorAsync(scope, id));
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
        var target = new AgentFeedResource(Guid.NewGuid());
        var access = new ToolAccess(alice, target);
        var agent = new FakeAgent();
        var builtIn = new BuiltInAgentDefinition("test.read", "1", "Read feed", "Synthetic agent.", "Original instructions.",
            [new(TestAgentTools.Feed, true), new(TestAgentTools.Mail, false)]);
        await using var services = BuildServices(factory, agent, access, configure: builder => builder.TayOs.AddBuiltInAgent(builtIn));
        await using var aliceScope = await services.OpenUserAsync(alice);
        await using var bobScope = await services.OpenUserAsync(bob);
        var aliceUser = aliceScope;
        var bobUser = bobScope;
        var agents = aliceUser.Agents.PrivateAgents;
        var otherAgents = bobUser.Agents.PrivateAgents;
        var requests = services.GetRequiredService<QueuedRequests>();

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
        // Copies start without image access, and a text-only tool can't be given it.
        Assert.Null(tool.ImageOptIn);
        Assert.All(copy.Tools, copied => Assert.False(copied.AllowImages));
        await Assert.ThrowsAsync<PrivateAgentException>(() => agents.SaveAsync(copy with
        {
            Tools = [copy.Tools[0] with { AllowImages = true }, copy.Tools[1]]
        }, default));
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

        var first = await agents.StartAsync(id, 1, true, default);
        var original = requests.Last(alice);
        // Another owner can't run this owner's agent, even with its exact request.
        var foreign = await Assert.ThrowsAsync<JobFailedException>(() => RequeueAsync(bobUser, original));
        Assert.Equal("agent_definition_unavailable", foreign.ErrorCode);
        await agents.SaveAsync(saved with { Title = "Private title", Instructions = "New private instructions." }, default);
        await Assert.ThrowsAsync<PrivateAgentException>(() => agents.SaveAsync(saved, default));
        await Assert.ThrowsAsync<PrivateAgentException>(() => agents.ArchiveAsync(id, 1, default));
        await Assert.ThrowsAsync<PrivateAgentException>(() => agents.StartAsync(id, 1, true, default));
        var stale = await Assert.ThrowsAsync<JobFailedException>(() => RequeueAsync(aliceUser, original));
        Assert.Equal("agent_definition_stale", stale.ErrorCode);
        var second = await agents.StartAsync(id, 2, true, default);
        var current = requests.Last(alice);
        var tampered = await Assert.ThrowsAsync<JobFailedException>(() => RequeueAsync(aliceUser, current,
            input => input["Definition"]!["Instructions"] = "Unapproved instructions."));
        Assert.Equal("agent_definition_stale", tampered.ErrorCode);
        await using (var withoutOptionalTool = BuildServices(factory, agent, access,
            protection: services.GetRequiredService<IDataProtectionProvider>(), configure: builder =>
        {
            builder.Services.Remove(builder.Services.Single(service =>
                service.ServiceType == typeof(AgentToolRegistration) && Equals(service.ServiceKey, TestAgentTools.Mail)));
        }))
        {
            await using var missingScope = await withoutOptionalTool.OpenUserAsync(alice);
            var missingTool = await missingScope.Agents.PrivateAgents.LoadAsync(default);
            Assert.DoesNotContain(missingTool.Tools, tool => tool.Id == TestAgentTools.Mail);
            Assert.Empty(Assert.Single(missingTool.Agents).UnavailableTools);
        }
        var revoked = await agents.StartAsync(id, 2, true, default);
        var grant = access.Revision;
        access.Revision = null;
        Assert.Equal([TestAgentTools.Feed], Assert.Single((await agents.LoadAsync(default)).Agents).UnavailableTools);
        access.Revision = grant;
        await agents.ArchiveAsync(id, 2, default);
        Assert.True(Assert.Single((await agents.LoadAsync(default)).Agents).Archived);
        await Assert.ThrowsAsync<PrivateAgentException>(() => agents.StartAsync(id, 2, true, default));
        // A request prepared before the archive can't start the archived agent.
        var archivedStart = await Assert.ThrowsAsync<JobFailedException>(() => RequeueAsync(aliceUser, current));
        Assert.Equal("agent_definition_unavailable", archivedStart.ErrorCode);
        // Copying and editing never changes the built-in itself.
        Assert.Equal(builtIn.Instructions, (await agents.PrepareCopyAsync(new(builtIn.Id, builtIn.Version,
            new Dictionary<string, string> { [tool.Id] = source }), default)).Instructions);
        await using var db = new OwnerContexts(factory).CreateDbContext(alice);
        var versions = await db.Database.SqlQuery<SavedRevision>($"""
            SELECT "Version", "ProtectedConfiguration" FROM agents.private_agent_revisions
            WHERE "OwnerId" = {alice} AND "DefinitionId" = {id} ORDER BY "Version"
            """).ToArrayAsync();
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
        Assert.Equal("agent_target_access", await ErrorAsync(aliceUser, revoked));
        Assert.Equal(2, agent.Requests.Count);
        access.Revision = grant;
        Assert.Null(await aliceUser.Jobs.RetryAsync(revoked.ToString(), default));
        Assert.False(await worker.ClaimAndRunAsync(default));

        static (string?, string?) Summary(AgentRunSummary run) => (run.Definition, run.Revision);
    }

    private sealed record SavedRevision(int Version, string ProtectedConfiguration);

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
                    [new SourceAttribution("Example", "https://example.test/projected")]) { SourceStatuses = ["Example: Available."] },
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
        await using var scope = await services.OpenUserAsync(owner);
        var user = scope;
        var start = (await user.Features.Get<IAgentWorkflowEntryPoints>()!.StartAsync(workflow.Kind, default))!;
        var queued = start.Job ?? throw new InvalidOperationException(start.Error);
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
            runs.AdmitAsync(user, workflow, request, db, ct);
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
        var feed = new AgentFeedResource(Guid.NewGuid());
        var access = new ToolAccess(alice, feed);
        var agent = new FakeAgent();
        var definition = new BuiltInAgentDefinition("test.briefing", "v1", "Briefing", "Synthetic agent.", "Summarize selected sources.",
            [new(TestAgentTools.Feed, true)]);
        var otherDefinition = new BuiltInAgentDefinition("test.other", "v1", "Other", "Synthetic agent.", "Summarize.",
            ImmutableArray<BuiltInAgentTool>.Empty);
        await using var services = BuildServices(factory, agent, access, configure: builder => builder.TayOs
            .AddBuiltInAgent(definition).AddBuiltInAgent(definition with { Version = "v2" })
            .AddBuiltInAgent(definition with { Version = "v3" }).AddBuiltInAgent(otherDefinition));
        await using var aliceScope = await services.OpenUserAsync(alice);
        await using var bobScope = await services.OpenUserAsync(bob);
        var aliceUser = aliceScope;
        var history = aliceUser.Agents.History;
        var otherHistory = bobScope.Agents.History;
        var source = feed.FeedId.ToString();
        using var worker = ActivatorUtilities.CreateInstance<JobWorker>(services);
        agent.Respond = async request =>
        {
            Assert.True(request.DiscardSessionFiles);
            var result = Assert.IsType<JsonElement>(await Assert.Single(request.Tools).InvokeAsync());
            Assert.Equal("Synthetic excerpt.", result.GetProperty("excerpt").GetString());
            await Assert.Single(request.Tools).InvokeAsync();
            return "The good result.";
        };

        var success = await StartBuiltInAsync(aliceUser, definition, source);
        Assert.True(await worker.ClaimAndRunAsync(default));
        Assert.False(await history.CancelAsync(success, default));
        var succeeded = (await history.ReadAsync(success, default))!;
        Assert.Equal(("v1", "Manual", WorkItemStatus.Completed), (succeeded.Run.Revision, succeeded.Run.Trigger, succeeded.Run.Status));
        Assert.Equal(new SourceAttribution($"Feed: {feed.FeedId}"), Assert.Single(succeeded.Result!.Sources));

        agent.Respond = _ => Task.FromResult("A different definition's result.");
        await StartBuiltInAsync(aliceUser, otherDefinition);
        Assert.True(await worker.ClaimAndRunAsync(default));

        var failed = await StartBuiltInAsync(aliceUser, definition with { Version = "v2" }, source);
        access.Revision = null;
        Assert.True(await worker.ClaimAndRunAsync(default));
        var failure = (await history.ReadAsync(failed, default))!;
        Assert.Equal(("v2", "Manual", WorkItemStatus.Failed), (failure.Run.Revision, failure.Run.Trigger, failure.Run.Status));
        Assert.Contains("Check the source and its permissions", failure.Run.Message);
        Assert.Null(failure.Result);
        Assert.Equal(("v1", "The good result."), (failure.LastSuccessful!.Revision, failure.LastSuccessful.Text));

        access.Revision = Guid.NewGuid();
        var cancelled = await StartBuiltInAsync(aliceUser, definition with { Version = "v3" }, source);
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
        var definition = new BuiltInAgentDefinition("test.briefing", "v1", "Briefing", "Synthetic agent.", "Generate a result.",
            ImmutableArray<BuiltInAgentTool>.Empty);
        await using var services = BuildServices(factory, agent, new(alice, new AgentFeedResource(Guid.NewGuid())),
            configure: builder => builder.TayOs.AddBuiltInAgent(definition));
        await using var aliceScope = await services.OpenUserAsync(alice);
        await using var bobScope = await services.OpenUserAsync(bob);
        var aliceUser = aliceScope;
        var bobUser = bobScope;
        var history = aliceUser.Agents.History;
        var bobHistory = bobUser.Agents.History;
        var completed = await StartBuiltInAsync(aliceUser, definition);
        using var worker = ActivatorUtilities.CreateInstance<JobWorker>(services);
        var queued = await StartBuiltInAsync(aliceUser, definition);
        Assert.Null((await history.ReadAsync(queued, default))!.LastSuccessful);
        Assert.True(await worker.ClaimAndRunAsync(default));
        var retained = (await history.ReadAsync(completed, default))!;
        var clock = new FakeTimeProvider(retained.Run.CompletedAt!.Value.AddDays(30).AddSeconds(-1));
        var jobLifecycle = aliceScope.ServiceProvider.GetRequiredService<IJobLifecycleStore>();
        var retention = new JobHistoryRetention(factory, jobLifecycle);
        await retention.PruneAsync(clock.GetUtcNow(), default);
        Assert.Equal("Synthetic result.", (await history.ReadAsync(completed, default))!.Result!.Text);
        Assert.Equal("Synthetic result.", (await history.ReadAsync(queued, default))!.LastSuccessful!.Text);

        var other = await StartBuiltInAsync(bobUser, definition);
        clock.Advance(TimeSpan.FromSeconds(1));
        await retention.PruneAsync(clock.GetUtcNow(), default);
        Assert.Null(await history.ReadAsync(completed, default));
        Assert.Null((await history.ReadAsync(queued, default))!.LastSuccessful);
        Assert.Equal(queued, Assert.Single((await history.ListAsync(null, default)).Runs).Id);

        var recent = await StartBuiltInAsync(aliceUser, definition);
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
        bool allowHostedInference = true, Action<HostApplicationBuilder>? configure = null,
        IDataProtectionProvider? protection = null)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration["AgentRuns:AllowHostedInference"] = allowHostedInference ? "true" : "false";
        var services = builder.Services;
        services.AddLogging();
        services.AddOwnerChanges();
        services.AddTaylorOsExecutionScopes();
        builder.TayOs.AddSystemDbContextFactory();
        services.AddSingleton<ITransientFailureDetector, TransientDatabaseFailureDetector>();
        services.AddSingleton(factory);
        protection ??= new EphemeralDataProtectionProvider();
        services.AddSingleton(protection);
        services.AddSingleton(new ProtectedCache(protection));
        services.AddSingleton<IAgentFactory>(agent);
        builder.TayOs.AddUserCopilot().AllowFakeProviders();
        services.AddTayOsUserHost();
        services.AddSingleton<ITestAgentReadSource>(access);
        builder.TayOs.AddTestAgentTools();
        services.AddTayOsCopilotSessions();
        services.AddJobSystemStore();
        services.AddSingleton<ISharedCache, PassThroughSharedCache>();
        services.AddSingleton<QueuedRequests>();
        builder.TayOs.AddJobs().AddAgents().AddFeatureProvider<IUserFeatureContext, QueuedRequests.Link>(order: 10);
        configure?.Invoke(builder);
        services.AddJobTestUser();
        return services.BuildServiceProvider();
    }

    /// <summary>Turns hosted inference on or off for a running host, as an operator changing its configuration would.</summary>
    private static void AllowHostedInference(IServiceProvider services, bool allowed)
    {
        var configuration = (IConfigurationRoot)services.GetRequiredService<IConfiguration>();
        configuration["AgentRuns:AllowHostedInference"] = allowed ? "true" : "false";
        configuration.Reload();
    }

    /// <summary>The scheduled work the Agents module registers, which dispatches due agent schedules.</summary>
    private static IScheduledWork Scheduler(IServiceProvider services) =>
        services.GetServices<IScheduledWork>().Single(work => work.GetType().Assembly == typeof(AgentsModule).Assembly);

    /// <summary>Starts <paramref name="agent"/> for <paramref name="user"/> with each tool reading <paramref name="source"/>.</summary>
    private static async Task<Guid> StartBuiltInAsync(ITayOsUser user, BuiltInAgentDefinition agent, string? source = null)
    {
        var start = await user.Agents.BuiltIn.StartAsync(agent.Id, agent.Version,
            source is null ? new Dictionary<string, string>() : agent.Tools.ToDictionary(tool => tool.Id, _ => source), true, default);
        return start.RunId ?? throw new InvalidOperationException(start.Error ?? "The agent didn't start.");
    }

    /// <summary>The error code a run finished with, as the owner's job queue reports it.</summary>
    private static async Task<string?> ErrorAsync(ITayOsUser user, Guid run) =>
        (await user.Jobs.GetByIdAsync(run.ToString()))!.ErrorCode;

    /// <summary>
    /// Queues <paramref name="request"/> again with its saved run input edited, as a replayed or tampered request would arrive.
    /// A new request ID makes it a new request unless <paramref name="replay"/> keeps the original.
    /// </summary>
    private static Task<WorkItemProgress> RequeueAsync(ITayOsUser user, TabWorkRequest request, Action<JsonObject>? edit = null,
        bool replay = false)
    {
        var input = JsonNode.Parse(request.Detail!)!.AsObject();
        edit?.Invoke(input);
        return user.Jobs.QueueAsync(request with { Id = replay ? request.Id : $"requeued-{Guid.NewGuid():N}", Detail = input.ToJsonString() });
    }

    /// <summary>Every request the host's owners queued, in order, as the job queue received them.</summary>
    private sealed class QueuedRequests
    {
        private readonly List<(Guid Owner, TabWorkRequest Request)> _requests = [];

        public IReadOnlyList<TabWorkRequest> Of(Guid owner)
        {
            lock (_requests)
            {
                return [.. _requests.Where(item => item.Owner == owner).Select(item => item.Request)];
            }
        }

        public TabWorkRequest Last(Guid owner) => Of(owner)[^1];

        private void Add(Guid owner, TabWorkRequest request)
        {
            lock (_requests)
            {
                _requests.Add((owner, request));
            }
        }

        /// <summary>Records each request after the Jobs owner link adds the user's queue.</summary>
        public sealed class Link : IFeatureProvider<IUserFeatureContext>
        {
            public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
            {
                var user = context.Host;
                if (user.Features.Get<IAgentOrchestratorService>() is { } jobs)
                {
                    user.Features.Set<IAgentOrchestratorService>(
                        new Recording(jobs, context.Services.GetRequiredService<QueuedRequests>(), user.Id));
                }
                return next();
            }
        }

        private sealed class Recording(IAgentOrchestratorService inner, QueuedRequests requests, Guid owner) : IAgentOrchestratorService
        {
            public Task<WorkItemProgress> QueueAsync(TabWorkRequest request, CancellationToken cancellationToken = default)
            {
                requests.Add(owner, request);
                return inner.QueueAsync(request, cancellationToken);
            }

            public Task<IReadOnlyList<WorkItemProgress>> GetAllAsync(CancellationToken cancellationToken = default) =>
                inner.GetAllAsync(cancellationToken);

            public Task<WorkItemProgress?> GetByIdAsync(string workItemId, CancellationToken cancellationToken = default) =>
                inner.GetByIdAsync(workItemId, cancellationToken);

            public Task<bool> CancelAsync(string workItemId, CancellationToken cancellationToken = default) =>
                inner.CancelAsync(workItemId, cancellationToken);

            public Task<WorkItemProgress?> RetryAsync(string workItemId, CancellationToken cancellationToken = default) =>
                inner.RetryAsync(workItemId, cancellationToken);
        }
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

    private sealed class ToolAccess(Guid ownerId, params AgentToolResource[] resources) : ITestAgentReadSource
    {
        public Guid? Revision { get; set; } = Guid.NewGuid();
        public List<(Guid Owner, AgentToolResource Resource)> Resolutions { get; } = [];
        public Func<CancellationToken, Task<string>> Read { get; set; } = _ => Task.FromResult("Synthetic excerpt.");

        public Task<string> ReadAsync(Guid owner, AgentToolResource resource, CancellationToken ct) => Read(ct);

        public IReadOnlyList<AgentToolScopeOption> List(Guid owner, Type resourceType) =>
            owner == ownerId ? [.. resources.Where(resource => resource.GetType() == resourceType)
                .Select(resource => new AgentToolScopeOption(Unit.TestSources.Value(resource), "Synthetic source"))] : [];

        public Task<Guid?> ReadRevisionAsync(Guid owner, AgentToolResource resource, CancellationToken ct)
        {
            var selected = resources.FirstOrDefault(candidate => candidate == resource);
            if (selected is not null)
            {
                Resolutions.Add((owner, selected));
            }
            return Task.FromResult(owner == ownerId && selected is not null ? Revision : null);
        }
    }
}
