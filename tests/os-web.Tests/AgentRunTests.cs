using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using TayOs.Components.Panes.AgentRuns;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Services.AgentRuns;
using TayOs.Tests.Infrastructure;
using Xunit;
using AIAgent = Microsoft.Agents.AI.AIAgent;

namespace TayOs.Tests;

[Collection(AppHostCollection.Name)]
public sealed class AgentRunTests(PostgresFixture postgres)
{
    [PostgresFact]
    public async Task ReplayAndLeaseRecoveryKeepTheFirstSnapshotAndPublishOnlyTheCurrentAttempt()
    {
        await using var database = await postgres.CreateAppMigratedAsync();
        var factory = database.CreateContextFactory();
        var users = new AppUserStore(factory, TimeProvider.System);
        var alice = await users.ResolveAsync("https://login.example.test", "alice", null, default);
        var bob = await users.ResolveAsync("https://login.example.test", "bob", null, default);
        var feed = new AgentFeedTarget(Guid.NewGuid());
        var access = new ToolAccess(alice, feed);
        var agent = new FakeAgent();
        await using var services = BuildServices(factory, agent, access);
        await using var aliceScope = services.CreateUserScope(alice);
        await using var bobScope = services.CreateUserScope(bob);
        var runs = aliceScope.ServiceProvider.GetRequiredService<AgentRunService>();
        var otherRuns = bobScope.ServiceProvider.GetRequiredService<AgentRunService>();
        var jobs = aliceScope.ServiceProvider.GetRequiredService<IAgentOrchestratorService>();
        var otherJobs = bobScope.ServiceProvider.GetRequiredService<IAgentOrchestratorService>();
        var definition = new AgentDefinitionSnapshot("test.agent", "v1", "Private configuration.", [new("test.feed", feed)]);
        var id = await runs.StartAsync("first", definition, AgentRunTrigger.Manual, true, default);
        Assert.Equal(id, await runs.StartAsync("first", definition with { Revision = "v2", Tools = [] },
            AgentRunTrigger.Cron, true, default));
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
        await db.Database.ExecuteSqlAsync($"""UPDATE jobs SET "LeaseUntil" = clock_timestamp() - interval '1 minute' WHERE "Id" = {id}""");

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
        Assert.Equal((alice, definition.Instructions), (request.Owner, request.Request.Instructions));
        Assert.Equal("read_selected_feed", Assert.Single(request.Request.Tools).Name);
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
        await using var database = await postgres.CreateAppMigratedAsync();
        var factory = database.CreateContextFactory();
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
        await using var scope = services.CreateUserScope(owner);
        var runs = scope.ServiceProvider.GetRequiredService<AgentRunService>();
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
            access.Revision = null;
            await using var db = factory.CreateDbContext();
            await db.Database.ExecuteSqlAsync($"""UPDATE jobs SET "AvailableAt" = clock_timestamp() WHERE "Id" = {id}""");
            Assert.True(await worker.ClaimAndRunAsync(default));
            Assert.Equal("agent_target_access", (await runs.GetAsync(id, default))!.Error);
            Assert.Single(agent.Requests);
        }
    }

    [PostgresFact]
    public async Task HistoryIsOwnerScopedAndKeepsTheLastSuccessThroughFailureAndCancellation()
    {
        await using var database = await postgres.CreateAppMigratedAsync();
        var factory = database.CreateContextFactory();
        var users = new AppUserStore(factory, TimeProvider.System);
        var alice = await users.ResolveAsync("https://login.example.test", "alice", null, default);
        var bob = await users.ResolveAsync("https://login.example.test", "bob", null, default);
        var feed = new AgentFeedTarget(Guid.NewGuid());
        var access = new ToolAccess(alice, feed);
        var agent = new FakeAgent();
        await using var services = BuildServices(factory, agent, access);
        await using var aliceScope = services.CreateUserScope(alice);
        await using var bobScope = services.CreateUserScope(bob);
        var runs = aliceScope.ServiceProvider.GetRequiredService<AgentRunService>();
        var history = aliceScope.ServiceProvider.GetRequiredService<IAgentRunsPaneSource>();
        var otherHistory = bobScope.ServiceProvider.GetRequiredService<IAgentRunsPaneSource>();
        var definition = new AgentDefinitionSnapshot("briefing", "v1", "Summarize selected sources.", [new("test.feed", feed)]);
        using var worker = ActivatorUtilities.CreateInstance<JobWorker>(services);
        agent.Respond = async request =>
        {
            Assert.Equal("Synthetic excerpt.", (await Assert.Single(request.Tools).InvokeAsync())?.ToString());
            return "The good result.";
        };

        var success = await runs.StartAsync("good", definition, AgentRunTrigger.Manual, true, default);
        Assert.True(await worker.ClaimAndRunAsync(default));
        Assert.False(await history.CancelAsync(success, default));
        var succeeded = (await history.ReadAsync(success, default))!;
        Assert.Equal(("v1", "Manual", WorkItemStatus.Completed), (succeeded.Run.Revision, succeeded.Run.Trigger, succeeded.Run.Status));
        Assert.Equal(new AgentRunSource("Example feed", "https://example.test/feed"), Assert.Single(succeeded.Result!.Sources));

        agent.Respond = _ => Task.FromResult("A different definition's result.");
        await runs.StartAsync("other-definition", definition with { Id = "other", Tools = [] }, AgentRunTrigger.Manual, true, default);
        Assert.True(await worker.ClaimAndRunAsync(default));

        var failed = await runs.StartAsync("failed", definition with { Revision = "v2" }, AgentRunTrigger.Cron, true, default);
        access.Revision = null;
        Assert.True(await worker.ClaimAndRunAsync(default));
        var failure = (await history.ReadAsync(failed, default))!;
        Assert.Equal(("v2", "Scheduled", WorkItemStatus.Failed), (failure.Run.Revision, failure.Run.Trigger, failure.Run.Status));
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
        Assert.False(await db.CopilotSessions.AnyAsync());
        Assert.Null((await db.Jobs.AsNoTracking().SingleAsync(job => job.Id == cancelled)).Result);
    }

    [PostgresFact]
    public async Task RetentionAndOwnerDeletionRemoveRunDataWithoutRemovingOtherOwnersWork()
    {
        await using var database = await postgres.CreateAppMigratedAsync();
        var factory = database.CreateContextFactory();
        var users = new AppUserStore(factory, TimeProvider.System);
        var alice = await users.ResolveAsync("https://login.example.test", "alice", null, default);
        var bob = await users.ResolveAsync("https://login.example.test", "bob", null, default);
        var agent = new FakeAgent();
        await using var services = BuildServices(factory, agent, new(alice, new(Guid.NewGuid())));
        await using var aliceScope = services.CreateUserScope(alice);
        await using var bobScope = services.CreateUserScope(bob);
        var runs = aliceScope.ServiceProvider.GetRequiredService<AgentRunService>();
        var history = aliceScope.ServiceProvider.GetRequiredService<IAgentRunsPaneSource>();
        var bobHistory = bobScope.ServiceProvider.GetRequiredService<IAgentRunsPaneSource>();
        var definition = new AgentDefinitionSnapshot("briefing", "v1", "Generate a result.", []);
        var completed = await runs.StartAsync("completed", definition, AgentRunTrigger.Manual, true, default);
        using var worker = ActivatorUtilities.CreateInstance<JobWorker>(services);
        var queued = await runs.StartAsync("queued", definition, AgentRunTrigger.Manual, true, default);
        Assert.Null((await history.ReadAsync(queued, default))!.LastSuccessful);
        Assert.True(await worker.ClaimAndRunAsync(default));
        var retained = (await history.ReadAsync(completed, default))!;
        var clock = new FakeTimeProvider(retained.Run.CompletedAt!.Value.AddDays(30).AddSeconds(-1));
        var retention = new DatabaseRetentionStore(factory, clock);
        await retention.PruneAsync(default);
        Assert.Equal("Synthetic result.", (await history.ReadAsync(completed, default))!.Result!.Text);
        Assert.Equal("Synthetic result.", (await history.ReadAsync(queued, default))!.LastSuccessful!.Text);

        var other = await bobScope.ServiceProvider.GetRequiredService<AgentRunService>()
            .StartAsync("queued", definition, AgentRunTrigger.Cron, true, default);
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
        bool allowHostedInference = true)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        var services = builder.Services;
        services.AddLogging();
        services.AddTaylorOsExecutionScopes();
        services.AddSingleton(factory);
        var protection = new EphemeralDataProtectionProvider();
        services.AddSingleton<IDataProtectionProvider>(protection);
        services.AddSingleton(new ProtectedCache(protection));
        services.AddScoped<IUserDbContextFactory, UserDbContextFactory>();
        services.AddSingleton<IAgentFactory>(agent);
        services.AddTayOsCopilotSessions();
        services.AddScoped<IAgentRunTool>(sp => new FeedTool(sp.GetRequiredService<ICurrentUser>(), access));
        services.AddAgentRunsPaneInputs();
        services.AddPostgresJobSystemStore();
        builder.AddSharedCache();
        builder.TayOs.AddJobs().AddAgentRuns();
        services.Configure<AgentRunOptions>(options => options.AllowHostedInference = allowHostedInference);
        return services.BuildServiceProvider();
    }

    private sealed class FakeAgent : IAgentFactory
    {
        public List<(Guid Owner, AgentRequest Request)> Requests { get; } = [];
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
                async (_, _) => new CopilotTurn(await Respond(request), false), new CopilotSessionErrors()));
        }
    }

    private sealed class ToolAccess(Guid ownerId, AgentFeedTarget target)
    {
        public Guid? Revision { get; set; } = Guid.NewGuid();
        public List<(Guid Owner, AgentRunTarget Target)> Resolutions { get; } = [];
        public Func<CancellationToken, Task<string>> Read { get; set; } = _ => Task.FromResult("Synthetic excerpt.");

        public Guid? Resolve(Guid owner, AgentRunTarget selected)
        {
            Resolutions.Add((owner, selected));
            return owner == ownerId && selected == target ? Revision : null;
        }
    }

    private sealed class FeedTool(ICurrentUser currentUser, ToolAccess access) : IAgentRunTool
    {
        public string Id => "test.feed";

        public Task<AgentRunToolBinding?> BindAsync(AgentRunTarget target, CancellationToken ct) =>
            Task.FromResult(access.Resolve(currentUser.User.Id, target) is Guid revision
                ? new AgentRunToolBinding(AIFunctionFactory.Create(access.Read, "read_selected_feed"), revision)
                {
                    Source = new("Example feed", "https://example.test/feed")
                }
                : null);
    }
}
