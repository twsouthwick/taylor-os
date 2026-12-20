using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Services.AgentRuns;
using TayOs.Services.News;
using TayOs.Testing.Plugin;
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
        await aliceScope.ServiceProvider.GetRequiredService<IAgentInferenceConsent>().SetAsync(true, default);
        Assert.Null(await bobScope.ServiceProvider.GetRequiredService<IAgentInferenceConsent>().ReadAsync(default));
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
        Assert.Equal(alice, request.Owner);
        Assert.EndsWith(definition.Instructions, request.Request.Instructions);
        Assert.Equal("test_feed", Assert.Single(request.Request.Tools).Name);
        Assert.NotEmpty(access.Resolutions);
        Assert.All(access.Resolutions, resolution => Assert.Equal((alice, feed), resolution));
    }

    [PostgresTheory]
    [InlineData("disabled", WorkItemStatus.Failed, "agent_inference_disabled")]
    [InlineData("entitlement", WorkItemStatus.Failed, "copilot_entitlement")]
    [InlineData("revoked", WorkItemStatus.Failed, "agent_target_access")]
    [InlineData("consent", WorkItemStatus.Failed, "agent_inference_not_authorized")]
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
        await scope.ServiceProvider.GetRequiredService<IAgentInferenceConsent>().SetAsync(true, default);
        var id = await runs.StartAsync("scenario", new("test.agent", "v1", "Summarize the selected feed.",
            [new("test.feed", feed)]), AgentRunTrigger.EntryPoint, true, default);
        agent.Respond = async () =>
        {
            switch (scenario)
            {
                case "revoked":
                    access.Revision = null;
                    break;
                case "consent":
                    var consent = scope.ServiceProvider.GetRequiredService<IAgentInferenceConsent>();
                    await consent.SetAsync(false, default);
                    await consent.SetAsync(true, default);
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
            await db.Database.ExecuteSqlAsync($"""UPDATE jobs SET "AvailableAt" = clock_timestamp() WHERE "Id" = {id}""");
            Assert.True(await worker.ClaimAndRunAsync(default));
            Assert.Equal("agent_target_access", (await runs.GetAsync(id, default))!.Error);
            Assert.Single(agent.Requests);
        }
    }

    [PostgresFact]
    public async Task NewsToolReadsOnlyBoundPublicFeedExcerptsInTheOwnersScope()
    {
        await using var database = await postgres.CreateAppMigratedAsync();
        var factory = database.CreateContextFactory();
        var users = new AppUserStore(factory, TimeProvider.System);
        var owner = await users.ResolveAsync("https://login.example.test", "owner", null, default);
        var other = await users.ResolveAsync("https://login.example.test", "other", null, default);
        var selected = new NewsSubscription { FeedUrl = "https://news.example.test/selected", Title = "Selected" };
        var unselected = new NewsSubscription { FeedUrl = "https://news.example.test/unselected", Title = "Unselected" };
        var timestamp = new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero);
        await using (var db = new OwnerContexts(factory).CreateDbContext(owner))
        {
            db.NewsSubscriptions.AddRange(selected, unselected);
            db.NewsEntries.AddRange(Entry(selected, "public", timestamp), Entry(selected, "older", timestamp.AddDays(-1)),
                Entry(selected, "private", timestamp.AddDays(1), privateFeed: true), Entry(unselected, "other", timestamp.AddDays(2)));
            await db.SaveChangesAsync();
        }

        var ownerStore = new NewsSubscriptionStore(new UserDbContextFactory(TestUsers.User(owner), factory));
        var otherStore = new NewsSubscriptionStore(new UserDbContextFactory(TestUsers.User(other), factory));
        var tool = new ReadAgentNews(ownerStore);
        var item = Assert.Single((await tool.ReadAsync(new(owner, new(selected.Id)), new(1), default)).UntrustedSourceItems);
        Assert.Equal(("public", "public excerpt", timestamp), (item.Reference, item.Excerpt, item.Timestamp!.Value));
        Assert.Null(await otherStore.ReadModelFeedRevisionAsync(selected.Id, default));
        Assert.Empty(await otherStore.ReadModelFeedExcerptsAsync(selected.Id, 10, default));
        var beforePause = await ownerStore.ReadModelFeedRevisionAsync(selected.Id, default);
        var selectedView = Assert.Single(await ownerStore.ListAsync(), feed => feed.Id == selected.Id);
        Assert.Equal(NewsEditResult.Updated, await ownerStore.EditAsync(selected.Id, selectedView.Version, selected.Title, null, paused: true));
        Assert.Null(await ownerStore.ReadModelFeedRevisionAsync(selected.Id, default));
        var pausedView = Assert.Single(await ownerStore.ListAsync(), feed => feed.Id == selected.Id);
        Assert.Equal(NewsEditResult.Updated, await ownerStore.EditAsync(selected.Id, pausedView.Version, selected.Title, null, paused: false));
        var resumedRevision = await ownerStore.ReadModelFeedRevisionAsync(selected.Id, default);
        Assert.NotNull(resumedRevision);
        Assert.NotEqual(beforePause, resumedRevision);
        Assert.True(await ownerStore.RemoveAsync(selected.Id));
        Assert.Null(await ownerStore.ReadModelFeedRevisionAsync(selected.Id, default));
        Assert.Empty(await ownerStore.ReadModelFeedExcerptsAsync(selected.Id, 10, default));

        static NewsEntry Entry(NewsSubscription subscription, string key, DateTimeOffset at, bool privateFeed = false) =>
            new()
            {
                SubscriptionId = subscription.Id, Key = key, ContentHash = key, FeedTitle = subscription.Title,
                Title = key, Excerpt = $"{key} excerpt", ArticleText = "Do not send the full article.",
                FirstSeenAtUtc = at, FromPrivateFeed = privateFeed
            };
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
        services.AddScoped<IAgentSourceAccess>(sp => new FeedAccess(sp.GetRequiredService<ICurrentUser>(), access));
        builder.TayOs.AddTestAgentTools();
        services.AddPostgresJobSystemStore();
        builder.AddSharedCache();
        builder.TayOs.AddJobs().AddAgentRuns();
        services.Configure<AgentRunOptions>(options => options.AllowHostedInference = allowHostedInference);
        return services.BuildServiceProvider();
    }

    private sealed class FeedAccess(ICurrentUser user, ToolAccess access) : IAgentSourceAccess
    {
        public Task<AgentSourceRevision?> ReadRevisionAsync(AgentRunTarget target, CancellationToken ct) =>
            Task.FromResult<AgentSourceRevision?>(access.Resolve(user.User.Id, target) is { } grant ? new(grant) : null);
    }

    private sealed class FakeAgent : IAgentFactory
    {
        public List<(Guid Owner, AgentRequest Request)> Requests { get; } = [];
        public Func<Task<string>> Respond { get; set; } = () => Task.FromResult("Synthetic result.");
        public CopilotFailure? Failure { get; init; }

        public ValueTask<AIAgent> CreateAsync(Guid ownerId, AgentRequest request, CancellationToken cancellationToken)
        {
            Requests.Add((ownerId, request));
            if (Failure is { } failure)
            {
                throw new CopilotServiceException(failure);
            }
            return ValueTask.FromResult<AIAgent>(new CopilotAgent(request.Name,
                async (_, _) => new CopilotTurn(await Respond(), false), new CopilotSessionErrors()));
        }
    }

    private sealed class ToolAccess(Guid ownerId, AgentFeedTarget target)
    {
        public Guid? Revision { get; set; } = Guid.NewGuid();
        public List<(Guid Owner, AgentRunTarget Target)> Resolutions { get; } = [];

        public Guid? Resolve(Guid owner, AgentRunTarget selected)
        {
            Resolutions.Add((owner, selected));
            return owner == ownerId && selected == target ? Revision : null;
        }
    }
}
