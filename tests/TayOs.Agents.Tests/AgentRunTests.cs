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
    public async Task ReplayingARunKeepsItsFirstProtectedSnapshot()
    {
        // Arrange
        await using var database = await postgres.CreateAgentsMigratedAsync();
        var factory = database.CreateAgentsContextFactory();
        var alice = await ResolveOwnerAsync(factory, "alice");
        var feed = new AgentFeedResource(Guid.NewGuid());
        var otherFeed = new AgentFeedResource(Guid.NewGuid());
        var access = new ToolAccess(alice, feed, otherFeed);
        var agent = new FakeAgent();
        var definition = new BuiltInAgentDefinition("test.agent", "v1", "Test agent", "Synthetic agent.", "Private configuration.",
            [new(TestAgentTools.Feed, true)]);
        await using var services = BuildServices(factory, agent, access, configure: builder => builder.TayOs.AddBuiltInAgent(definition));
        await using var aliceScope = await services.OpenUserAsync(alice);
        var id = await StartBuiltInAsync(aliceScope, definition, feed.FeedId.ToString());
        await using var db = new OwnerContexts(factory).CreateDbContext(alice);
        var original = await db.Jobs.AsNoTracking().SingleAsync();

        // Act
        // Replaying the request ID with a different, still-granted tool target returns the first run
        // and keeps its saved snapshot rather than queuing another or replacing it.
        var replayed = await RequeueAsync(aliceScope, services.GetRequiredService<QueuedRequests>().Last(alice),
            input => input["Definition"]!["Tools"]![0]!["Target"]!["FeedId"] = otherFeed.FeedId.ToString(), replay: true);

        // Assert
        Assert.Equal(id.ToString(), replayed.Id);
        var row = await db.Jobs.AsNoTracking().SingleAsync();
        Assert.Equal(original.Payload, row.Payload);
        Assert.Equal(original.ProtectedInput, row.ProtectedInput);
        using var payload = JsonDocument.Parse(row.Payload);
        Assert.Equal("SnapshotId", Assert.Single(payload.RootElement.EnumerateObject()).Name);
        Assert.NotNull(row.ProtectedInput);
        Assert.DoesNotContain(definition.Instructions, row.ProtectedInput);
        Assert.DoesNotContain(feed.FeedId.ToString(), row.ProtectedInput);
    }

    [PostgresTheory]
    [InlineData("recover")]
    [InlineData("finish-stale")]
    [InlineData("claim-again")]
    public async Task OnlyTheCurrentLeaseCanPublishAfterRecovery(string scenario)
    {
        // Arrange
        await using var database = await postgres.CreateAgentsMigratedAsync();
        var factory = database.CreateAgentsContextFactory();
        var alice = await ResolveOwnerAsync(factory, "alice");
        var feed = new AgentFeedResource(Guid.NewGuid());
        var access = new ToolAccess(alice, feed);
        var agent = new FakeAgent();
        var definition = new BuiltInAgentDefinition("test.agent", "v1", "Test agent", "Synthetic agent.", "Private configuration.",
            [new(TestAgentTools.Feed, true)]);
        await using var services = BuildServices(factory, agent, access, configure: builder => builder.TayOs.AddBuiltInAgent(definition));
        await using var scope = await services.OpenUserAsync(alice);
        var id = await StartBuiltInAsync(scope, definition, feed.FeedId.ToString());
        access.Resolutions.Clear();
        await using var db = new OwnerContexts(factory).CreateDbContext(alice);
        await using var system = await services.GetRequiredService<IServiceScopeFactory>().CreateSystemScopeAsync();
        var claims = system.ServiceProvider.GetRequiredService<IJobClaimStore>();
        var leases = system.ServiceProvider.GetRequiredService<IJobLeaseStore>();
        var stale = await claims.ClaimAsync(default) ?? throw new InvalidOperationException("The run was not claimed.");
        await db.Database.ExecuteSqlAsync($"""UPDATE jobs.jobs SET "LeaseUntil" = clock_timestamp() - interval '1 minute' WHERE "Id" = {id}""");

        using var worker = ActivatorUtilities.CreateInstance<JobWorker>(services);
        if (scenario != "recover")
        {
            await worker.ClaimAndRunAsync(default);
        }

        // Act
        var published = scenario == "finish-stale"
            ? await leases.FinishAsync(stale, WorkItemStatus.Completed, "Stale attempt.", null,
                new JobResult([new("stale", "Stale", "Stale")], [], 1, 0), TimeSpan.Zero, default)
            : await worker.ClaimAndRunAsync(default);

        // Assert
        Assert.Equal(scenario == "recover", published);
        var detail = (await scope.Agents.History.ReadAsync(id, default))!;
        var state = detail.Run;
        Assert.Equal(("v1", "Manual", WorkItemStatus.Completed), (state.Revision, state.Trigger, state.Status));
        Assert.True(state.CreatedAt <= state.StartedAt && state.StartedAt <= state.CompletedAt && state.StartedAt <= state.UpdatedAt);
        Assert.Equal(2, (await db.Jobs.AsNoTracking().SingleAsync()).Attempts);
        Assert.Equal("Synthetic result.", Assert.Single((await scope.Jobs.GetByIdAsync(id.ToString()))!.Summaries).Value);
        var request = Assert.Single(agent.Requests);
        Assert.Equal(alice, request.Owner);
        Assert.EndsWith(definition.Instructions, request.Request.Instructions);
        Assert.Equal("test_feed", Assert.Single(request.Request.Tools).Name);
        Assert.Empty(detail.Result!.Sources);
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
    [InlineData("retry-after-grant-change", WorkItemStatus.Failed, "agent_target_access")]
    [InlineData("private-revoked", WorkItemStatus.Failed, "agent_target_access")]
    [InlineData("private-revoked-retry", WorkItemStatus.Failed, "agent_target_access")]
    public async Task WorkerDoesNotPublishFailedOrCancelledOutput(string scenario, WorkItemStatus status, string? error)
    {
        // Arrange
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
                "transient" or "retry-after-grant-change" => CopilotFailure.RateLimited,
                _ => null
            }
        };
        var definition = new BuiltInAgentDefinition("test.agent", "v1", "Test agent", "Synthetic agent.",
            "Summarize the selected feed.", [new(TestAgentTools.Feed, true)]);
        await using var services = BuildServices(factory, agent, access, configure: builder => builder.TayOs.AddBuiltInAgent(definition));
        await using var scope = await services.OpenUserAsync(owner);
        var jobs = scope.Jobs;
        var privateRun = scenario is "private-revoked" or "private-revoked-retry";
        var privateAgents = scope.Agents.PrivateAgents;
        Guid id;
        if (privateRun)
        {
            await privateAgents.SaveAsync(new(null, null, "Private title", "Read the feed.",
                [new(TestAgentTools.Feed, true, feed.FeedId.ToString())]), default);
            var saved = (await privateAgents.LoadAsync(default)).Agents.Single().Draft;
            id = await privateAgents.StartAsync(saved.Id!.Value, saved.Revision!.Value, true, default);
            await privateAgents.ArchiveAsync(saved.Id.Value, saved.Revision.Value, default);
        }
        else
        {
            id = await StartBuiltInAsync(scope, definition, feed.FeedId.ToString());
        }
        if (scenario == "disabled")
        {
            // The operator turns hosted inference off after the run was queued.
            AllowHostedInference(services, false);
        }
        bool? cancellationAccepted = null;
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
                    cancellationAccepted = await jobs.CancelAsync(id.ToString());
                    break;
            }
            return "Do not publish.";
        };

        using var worker = ActivatorUtilities.CreateInstance<JobWorker>(services);
        var grant = access.Revision;
        if (privateRun)
        {
            access.Revision = null;
        }
        if (scenario == "retry-after-grant-change")
        {
            await worker.ClaimAndRunAsync(default);
            access.Revision = Guid.NewGuid();
            await using var db = factory.CreateDbContext();
            await db.Database.ExecuteSqlAsync($"""UPDATE jobs.jobs SET "AvailableAt" = clock_timestamp() WHERE "Id" = {id}""");
        }

        bool? privateRunProcessed = null;
        if (scenario == "private-revoked-retry")
        {
            privateRunProcessed = await worker.ClaimAndRunAsync(default);
            access.Revision = grant;
        }
        var retryingPrivate = scenario == "private-revoked-retry";

        // Act
        object? outcome = retryingPrivate
            ? await jobs.RetryAsync(id.ToString())
            : await worker.ClaimAndRunAsync(default);

        // Assert
        if (retryingPrivate)
        {
            Assert.True(privateRunProcessed);
            Assert.Null(outcome);
            Assert.Single((await scope.Agents.History.ListAsync(null, default)).Runs);
        }
        else
        {
            Assert.True(Assert.IsType<bool>(outcome));
        }
        var state = (await scope.Agents.History.ReadAsync(id, default))!.Run;
        Assert.Equal((status, error), (state.Status, await ErrorAsync(scope, id)));
        if (scenario == "revoked")
        {
            Assert.Contains("Check the source and its permissions", state.Message);
            Assert.Null((await scope.Agents.History.ReadAsync(id, default))!.Result);
        }
        Assert.Empty((await jobs.GetByIdAsync(id.ToString()))!.Summaries);
        Assert.Equal(scenario == "disabled" || privateRun ? 0 : 1, agent.Requests.Count);
        if (scenario == "cancelled")
        {
            Assert.True(cancellationAccepted);
        }
    }

    [PostgresFact]
    public async Task EditingAPrivateCopyPersistsBothProtectedRevisions()
    {
        // Arrange
        await using var database = await postgres.CreateAgentsMigratedAsync();
        var factory = database.CreateAgentsContextFactory();
        var alice = await ResolveOwnerAsync(factory, "alice");
        var target = new AgentFeedResource(Guid.NewGuid());
        var builtIn = new BuiltInAgentDefinition("test.read", "1", "Read feed", "Synthetic agent.", "Original instructions.",
            [new(TestAgentTools.Feed, true), new(TestAgentTools.Mail, false)]);
        await using var services = BuildServices(factory, new FakeAgent(), new(alice, target),
            configure: builder => builder.TayOs.AddBuiltInAgent(builtIn));
        await using var scope = await services.OpenUserAsync(alice);
        var agents = scope.Agents.PrivateAgents;
        var request = new BuiltInAgentCopy(builtIn.Id, builtIn.Version,
            new Dictionary<string, string> { [TestAgentTools.Feed] = target.FeedId.ToString() });
        var copy = await agents.PrepareCopyAsync(request, default);
        await agents.SaveAsync(copy, default);
        var saved = (await agents.LoadAsync(default)).Agents.Single().Draft;
        var id = saved.Id!.Value;

        // Act
        await agents.SaveAsync(saved with { Title = "Private title", Instructions = "New private instructions." }, default);

        // Assert
        var updated = Assert.Single((await agents.LoadAsync(default)).Agents).Draft;
        Assert.Equal(("Private title", "New private instructions.", (int?)2), (updated.Title, updated.Instructions, updated.Revision));
        Assert.Equal(builtIn.Instructions, (await agents.PrepareCopyAsync(request, default)).Instructions);
        await using var db = new OwnerContexts(factory).CreateDbContext(alice);
        var versions = await db.Database.SqlQuery<SavedRevision>($"""
            SELECT "Version", "ProtectedConfiguration" FROM agents.private_agent_revisions
            WHERE "OwnerId" = {alice} AND "DefinitionId" = {id} ORDER BY "Version"
            """).ToArrayAsync();
        Assert.Equal([1, 2], versions.Select(row => row.Version));
        Assert.DoesNotContain(builtIn.Instructions, versions[0].ProtectedConfiguration);
        Assert.DoesNotContain(updated.Instructions, versions[1].ProtectedConfiguration);
    }

    [PostgresTheory]
    [InlineData("foreign", "agent_definition_unavailable")]
    [InlineData("archive", "agent_definition_unavailable")]
    [InlineData("older", "agent_definition_stale")]
    [InlineData("tampered", "agent_definition_stale")]
    [InlineData("start-foreign", null)]
    [InlineData("start-archive", null)]
    [InlineData("start-older", null)]
    public async Task AdmissionRejectsPrivateRequestsThatDoNotMatchTheCurrentOwnedDefinition(string scenario, string? errorCode)
    {
        // Arrange
        await using var database = await postgres.CreateAgentsMigratedAsync();
        var factory = database.CreateAgentsContextFactory();
        var alice = await ResolveOwnerAsync(factory, "alice");
        var owner = scenario is "foreign" or "start-foreign" ? await ResolveOwnerAsync(factory, "bob") : alice;
        await using var services = BuildServices(factory, new FakeAgent(), new(alice));
        await using var scope = await services.OpenUserAsync(alice);
        await using var requester = await services.OpenUserAsync(owner);
        var agents = scope.Agents.PrivateAgents;
        var saved = await SavePrivateAsync(agents, "Mine", "Original instructions.");
        await agents.StartAsync(saved.Id!.Value, 1, true, default);
        var request = services.GetRequiredService<QueuedRequests>().Last(alice);
        if (scenario is "older" or "start-older")
        {
            await agents.SaveAsync(saved with { Instructions = "Revised instructions." }, default);
        }
        if (scenario is "archive" or "start-archive")
        {
            await agents.ArchiveAsync(saved.Id!.Value, 1, default);
        }
        Action<JsonObject>? edit = scenario == "tampered"
            ? input => input["Definition"]!["Instructions"] = "Unapproved instructions." : null;

        // Act
        var error = await Record.ExceptionAsync(() => errorCode is null
            ? requester.Agents.PrivateAgents.StartAsync(saved.Id!.Value, 1, true, default)
            : RequeueAsync(requester, request, edit));

        // Assert
        if (errorCode is null)
        {
            Assert.IsType<PrivateAgentException>(error);
        }
        else
        {
            Assert.Equal(errorCode, Assert.IsType<JobFailedException>(error).ErrorCode);
        }
        Assert.Single((await scope.Agents.History.ListAsync(null, default)).Runs);
        if (scenario is "foreign" or "start-foreign")
        {
            Assert.Empty((await requester.Agents.History.ListAsync(null, default)).Runs);
        }
        if (scenario is "archive" or "start-archive")
        {
            Assert.True(Assert.Single((await agents.LoadAsync(default)).Agents).Archived);
        }
    }

    private sealed record SavedRevision(int Version, string ProtectedConfiguration);

    [PostgresTheory]
    [InlineData("projected")]
    [InlineData("unreadable")]
    [InlineData("fallback")]
    public async Task AnyRegisteredWorkflowKindRunsItsStepAndAppearsInHistory(string projection)
    {
        // Arrange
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

        // Act
        var ran = await worker.ClaimAndRunAsync(default);

        // Assert
        Assert.True(ran);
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

    [PostgresTheory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task OnlyTheOwnerCanCancelARunWithoutReplacingTheLastSuccess(bool cancelAsOwner, bool whileQueued)
    {
        // Arrange
        await using var database = await postgres.CreateAgentsMigratedAsync();
        var factory = database.CreateAgentsContextFactory();
        var alice = await ResolveOwnerAsync(factory, "alice");
        var bob = await ResolveOwnerAsync(factory, "bob");
        var feed = new AgentFeedResource(Guid.NewGuid());
        var access = new ToolAccess(alice, feed);
        var agent = new FakeAgent();
        var definition = new BuiltInAgentDefinition("test.briefing", "v1", "Briefing", "Synthetic agent.", "Summarize selected sources.",
            [new(TestAgentTools.Feed, true)]);
        await using var services = BuildServices(factory, agent, access, configure: builder => builder.TayOs.AddBuiltInAgent(definition));
        await using var aliceScope = await services.OpenUserAsync(alice);
        await using var bobScope = await services.OpenUserAsync(bob);
        var history = aliceScope.Agents.History;
        var requester = cancelAsOwner ? history : bobScope.Agents.History;
        using var worker = ActivatorUtilities.CreateInstance<JobWorker>(services);
        var source = feed.FeedId.ToString();
        object? excerpt = null;
        agent.Respond = async request =>
        {
            var tool = request.Tools.Single();
            excerpt = await tool.InvokeAsync();
            await tool.InvokeAsync();
            return "The good result.";
        };
        var success = await StartBuiltInAsync(aliceScope, definition, source);
        var completedSuccessfully = await worker.ClaimAndRunAsync(default);
        var running = await StartBuiltInAsync(aliceScope, definition, source);
        var queued = await history.ReadAsync(running, default);
        var newest = (await history.ListAsync(null, default)).Runs.FirstOrDefault();
        var foreignSuccess = await bobScope.Agents.History.ReadAsync(success, default);

        var toolStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTool = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var toolCallsFinished = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        access.Read = async ct =>
        {
            Interlocked.Increment(ref calls);
            toolStarted.TrySetResult();
            await releaseTool.Task.WaitAsync(ct);
            return "Synthetic excerpt.";
        };
        agent.Respond = async request =>
        {
            var tool = request.Tools.Single();
            var interrupted = 0;
            for (var turn = 0; turn < 2; turn++)
            {
                try
                {
                    await tool.InvokeAsync();
                }
                catch (OperationCanceledException)
                {
                    interrupted++;
                }
            }
            toolCallsFinished.SetResult(interrupted);
            return "The new result.";
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var execution = whileQueued ? null : worker.ClaimAndRunAsync(timeout.Token);
        AgentRunDetail? runningBeforeCancel = null;
        if (execution is not null)
        {
            await toolStarted.Task.WaitAsync(timeout.Token);
            runningBeforeCancel = await history.ReadAsync(running, timeout.Token);
        }
        bool cancelled;

        // Act
        try
        {
            cancelled = await requester.CancelAsync(running, timeout.Token);
        }
        finally
        {
            if (!cancelAsOwner)
            {
                releaseTool.TrySetResult();
            }
        }

        // Assert
        Assert.True(completedSuccessfully);
        Assert.Equal(running, newest?.Id);
        Assert.Equal(WorkItemStatus.Queued, queued?.Run.Status);
        Assert.Null(foreignSuccess);
        Assert.Equal(cancelAsOwner, cancelled);
        if (execution is not null)
        {
            Assert.Equal(WorkItemStatus.Running, runningBeforeCancel?.Run.Status);
            Assert.True(await execution.WaitAsync(timeout.Token));
            Assert.Equal(cancelAsOwner ? 2 : 0, await toolCallsFinished.Task.WaitAsync(timeout.Token));
            Assert.Equal(cancelAsOwner ? 1 : 2, calls);
        }
        var detail = (await history.ReadAsync(running, default))!;
        Assert.Equal(whileQueued ? WorkItemStatus.Queued : cancelAsOwner ? WorkItemStatus.Cancelled : WorkItemStatus.Completed, detail.Run.Status);
        if (cancelAsOwner)
        {
            Assert.Null(detail.Result);
            Assert.Equal("The good result.", detail.LastSuccessful!.Text);
        }
        else
        {
            Assert.Empty((await requester.ListAsync(null, default)).Runs);
            Assert.Null(await requester.ReadAsync(running, default));
            if (whileQueued)
            {
                Assert.Null(await bobScope.Jobs.GetByIdAsync(running.ToString()));
            }
        }
        var succeeded = (await history.ReadAsync(success, default))!;
        Assert.Equal(("v1", "Manual", WorkItemStatus.Completed), (succeeded.Run.Revision, succeeded.Run.Trigger, succeeded.Run.Status));
        Assert.True(agent.Requests[0].Request.DiscardSessionFiles);
        Assert.Equal("Synthetic excerpt.", Assert.IsType<JsonElement>(excerpt).GetProperty("excerpt").GetString());
        Assert.Equal(new SourceAttribution($"Feed: {feed.FeedId}"), Assert.Single(succeeded.Result!.Sources));
        await using var db = new OwnerContexts(factory).CreateDbContext(alice);
        Assert.Contains(success, await db.CopilotSessions.AsNoTracking().Select(session => session.JobId).ToListAsync());
        await using var otherDb = new OwnerContexts(factory).CreateDbContext(bob);
        Assert.False(await otherDb.CopilotSessions.AnyAsync());
        if (cancelAsOwner)
        {
            Assert.Null((await db.Jobs.AsNoTracking().SingleAsync(job => job.Id == running)).Result);
        }
    }

    [PostgresTheory]
    [InlineData(-1)]
    [InlineData(0)]
    public async Task RetentionPrunesCompletedRunsAtTheCutoffWithoutPruningQueuedRuns(int secondsFromCutoff)
    {
        // Arrange
        await using var database = await postgres.CreateAgentsMigratedAsync();
        var factory = database.CreateAgentsContextFactory();
        var alice = await ResolveOwnerAsync(factory, "alice");
        var agent = new FakeAgent();
        var definition = new BuiltInAgentDefinition("test.briefing", "v1", "Briefing", "Synthetic agent.", "Generate a result.",
            ImmutableArray<BuiltInAgentTool>.Empty);
        await using var services = BuildServices(factory, agent, new(alice, new AgentFeedResource(Guid.NewGuid())),
            configure: builder => builder.TayOs.AddBuiltInAgent(definition));
        await using var aliceScope = await services.OpenUserAsync(alice);
        var aliceUser = aliceScope;
        var history = aliceUser.Agents.History;
        var completed = await StartBuiltInAsync(aliceUser, definition);
        using var worker = ActivatorUtilities.CreateInstance<JobWorker>(services);
        var queued = await StartBuiltInAsync(aliceUser, definition);
        var waitingBeforeCompletion = await history.ReadAsync(queued, default);
        await worker.ClaimAndRunAsync(default);
        var retained = (await history.ReadAsync(completed, default))!;
        var clock = new FakeTimeProvider(retained.Run.CompletedAt!.Value.AddDays(30).AddSeconds(secondsFromCutoff));
        var jobLifecycle = aliceScope.ServiceProvider.GetRequiredService<IJobLifecycleStore>();
        var retention = new JobHistoryRetention(factory, jobLifecycle);
        // Act
        await retention.PruneAsync(clock.GetUtcNow(), default);

        // Assert
        Assert.NotNull(waitingBeforeCompletion);
        Assert.Null(waitingBeforeCompletion.LastSuccessful);
        Assert.Equal("Synthetic result.", retained.Result!.Text);
        var completedRun = await history.ReadAsync(completed, default);
        if (secondsFromCutoff < 0)
        {
            Assert.Equal("Synthetic result.", Assert.IsType<AgentRunDetail>(completedRun).Result!.Text);
        }
        else
        {
            Assert.Null(completedRun);
            Assert.Equal(queued, Assert.Single((await history.ListAsync(null, default)).Runs).Id);
        }
        var waiting = (await history.ReadAsync(queued, default))!;
        Assert.Equal(WorkItemStatus.Queued, waiting.Run.Status);
        Assert.Equal(secondsFromCutoff < 0 ? "Synthetic result." : null, waiting.LastSuccessful?.Text);
    }

    [PostgresFact]
    public async Task DeletingAnOwnerCascadesTheirRunDataWithoutRemovingAnotherOwnersRun()
    {
        // Arrange
        await using var database = await postgres.CreateAgentsMigratedAsync();
        var factory = database.CreateAgentsContextFactory();
        var alice = await ResolveOwnerAsync(factory, "alice");
        var bob = await ResolveOwnerAsync(factory, "bob");
        var definition = new BuiltInAgentDefinition("test.briefing", "v1", "Briefing", "Synthetic agent.", "Generate a result.", []);
        await using var services = BuildServices(factory, new FakeAgent(), new(alice),
            configure: builder => builder.TayOs.AddBuiltInAgent(definition));
        await using var aliceScope = await services.OpenUserAsync(alice);
        await using var bobScope = await services.OpenUserAsync(bob);
        var completed = await StartBuiltInAsync(aliceScope, definition);
        using var worker = ActivatorUtilities.CreateInstance<JobWorker>(services);
        var ran = await worker.ClaimAndRunAsync(default);
        var resultBeforeDeletion = await aliceScope.Agents.History.ReadAsync(completed, default);
        var other = await StartBuiltInAsync(bobScope, definition);
        await using var db = new OwnerContexts(factory).CreateDbContext(alice);
        db.Owners.Remove(await db.Owners.SingleAsync());

        // Act
        await db.SaveChangesAsync();

        // Assert
        Assert.True(ran);
        Assert.NotNull(resultBeforeDeletion?.Result);
        Assert.Empty((await aliceScope.Agents.History.ListAsync(null, default)).Runs);
        Assert.Equal(other, Assert.Single((await bobScope.Agents.History.ListAsync(null, default)).Runs).Id);
    }

    private static Task<Guid> ResolveOwnerAsync(IDbContextFactory<TayOsDbContext> factory, string name) =>
        new AppUserStore(factory, TimeProvider.System).ResolveAsync("https://login.example.test", name, null, default);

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
