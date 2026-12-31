using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Agents;
using TayOs.Components.Panes.News;
using TayOs.Data;
using TayOs.Models;
using TayOs.News;
using TayOs.Services;
using TayOs.Services.Agents;
using TayOs.Services.News;
using TayOs.Tests.Infrastructure;
using Xunit;
using AIAgent = Microsoft.Agents.AI.AIAgent;

namespace TayOs.Tests;

/// <summary>
/// The News digest runs as an agent workflow, so it crosses the News and Agents modules and the host's pane adapter.
/// The module only sees agent runs through the Plugins workflow seam and the Core agent contracts.
/// </summary>
[Collection(AppHostCollection.Name)]
public sealed class NewsDigestAgentTests(PostgresFixture postgres)
{
    [PostgresFact]
    public async Task AQueuedLegacyNewsDigestWithoutAnApprovedSnapshotFailsBeforeUsingInference()
    {
        // Arrange
        await using var database = await postgres.CreateNewsAndAgentsMigratedAsync();
        var factory = database.CreateNewsAndAgentsContextFactory();
        var users = new AppUserStore(factory, TimeProvider.System);
        var owner = await users.ResolveAsync("https://login.example.test", "news-owner", null, default);
        var agent = new FakeAgent();
        var now = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        var feed = await NewsTestData.AddFeedAsync(factory, owner, "https://news.example.test/feed", "Synthetic feed");
        await NewsTestData.AddEntryAsync(factory, owner, feed, "public", "Public excerpt.",
            "https://news.example.test/story", now, privateFeed: false);
        await using (var legacy = BuildServices(factory, agent, configure: builder =>
            builder.TayOs.AddJob<DashboardJobPayload, IJobHandler<DashboardJobPayload>>(NewsJobKinds.DigestNews,
                replaySafe: true, lane: ":news", coalescing: JobCoalescing.SameKind, connection: JobConnection.None)))
        {
            await using var scope = await legacy.OpenUserAsync(owner);
            await scope.Jobs.QueueAsync(new("legacy", "news",
                "Refresh News digest", Kind: NewsJobKinds.DigestNews));
        }

        await using var services = BuildServices(factory, agent, configure: builder =>
        {
            builder.Services.AddSingleton<TimeProvider>(new FakeTimeProvider(now));
            builder.TayOs.AddNews().AddAgents();
        });
        await using var ownerScope = await services.OpenUserAsync(owner);
        var history = ownerScope.Agents.History;
        var queued = (await history.ListAsync(null, default)).Runs.ToArray();
        using var worker = ActivatorUtilities.CreateInstance<JobWorker>(services);

        // Act
        var claimed = await worker.ClaimAndRunAsync(default);
        var claimedAgain = await worker.ClaimAndRunAsync(default);
        var obsolete = await history.ReadAsync(queued.First().Id, default);

        // Assert
        Assert.Single(queued);
        Assert.True(claimed);
        Assert.False(claimedAgain);
        Assert.Equal(WorkItemStatus.Failed, obsolete!.Run.Status);
        Assert.Empty(agent.Requests);
    }

    [PostgresFact]
    public async Task NewsDigestPreservesTheLastSuccessOnFailure()
    {
        // Arrange
        await using var database = await postgres.CreateNewsAndAgentsMigratedAsync();
        var factory = database.CreateNewsAndAgentsContextFactory();
        var users = new AppUserStore(factory, TimeProvider.System);
        var owner = await users.ResolveAsync("https://login.example.test", "news-owner", null, default);
        var other = await users.ResolveAsync("https://login.example.test", "other-owner", null, default);
        var now = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        const string url = "https://news.example.test/story";
        var agent = new FakeAgent
        {
            Respond = _ => Task.FromResult("""
                {"developments":[{"conflictingReports":false,"statements":[{"text":"Public excerpt.","articleIds":["a1"]}]}]}
                """)
        };
        var feed = await NewsTestData.AddFeedAsync(factory, owner, "https://news.example.test/feed", "Synthetic feed");
        await NewsTestData.AddEntryAsync(factory, owner, feed, "public", "Public excerpt.", url, now, privateFeed: false);
        await NewsTestData.AddEntryAsync(factory, owner, feed, "private", "Private excerpt.", url, now, privateFeed: true);

        await using var services = BuildServices(factory, agent, configure: builder =>
        {
            builder.Services.AddSingleton<TimeProvider>(new FakeTimeProvider(now));
            builder.TayOs.AddNews().AddAgents().AddFeatureProvider<IUserFeatureContext, NewsPaneInputs.Link>();
            builder.Services.AddNewsPaneInputs();
        });
        await using var ownerScope = await services.OpenUserAsync(owner);
        var pane = ownerScope.Features.Get<INewsDigestRuns>()!;
        var history = ownerScope.Agents.History;
        using var worker = ActivatorUtilities.CreateInstance<JobWorker>(services);
        await using var db = new OwnerContexts(factory).CreateDbContext(owner);
        await using var otherScope = await services.OpenUserAsync(other);
        var otherHistory = otherScope.Agents.History;

        // Act
        var run = (await pane.StartAsync(default)).Job!;
        var duplicate = (await pane.StartAsync(default)).Job!;
        var id = Guid.Parse(run.Id);
        var saved = await db.Jobs.AsNoTracking().SingleAsync(job => job.Id == id);
        var successfulClaim = await worker.ClaimAndRunAsync(default);
        var duplicateClaim = await worker.ClaimAndRunAsync(default);
        var successful = (await history.ReadAsync(id, default))!;
        var successfulRequests = agent.Requests.ToArray();
        var successfulPrompts = agent.Prompts.ToArray();
        var cancelled = Guid.Parse((await pane.StartAsync(default)).Job!.Id);
        var cancellationAccepted = await history.CancelAsync(cancelled, default);
        var failed = Guid.Parse((await pane.StartAsync(default)).Job!.Id);
        agent.Respond = _ => Task.FromResult("Not a digest.");
        var failedClaim = await worker.ClaimAndRunAsync(default);
        var cancelledDetail = (await history.ReadAsync(cancelled, default))!;
        var failedDetail = (await history.ReadAsync(failed, default))!;
        var digest = await ownerScope.News.GroupedDigest.ReadLatestAsync(default);
        var otherRuns = await otherHistory.ListAsync(null, default);
        var otherCancelled = await otherHistory.CancelAsync(id, default);

        // Assert
        Assert.Equal(run.Id, duplicate.Id);
        Assert.NotNull(saved.ProtectedInput);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<DashboardJobPayload>(saved.Payload));
        Assert.True(successfulClaim);
        Assert.False(duplicateClaim);
        Assert.Equal(("News digest", "1", "Dashboard", WorkItemStatus.Completed),
            (successful.Run.Definition, successful.Run.Revision, successful.Run.Trigger, successful.Run.Status));
        Assert.Equal("Public excerpt.", successful.Result!.Text);
        Assert.Equal(new SourceAttribution("news.example.test", url), Assert.Single(successful.Result.Sources));
        Assert.All(successfulRequests, request =>
        {
            Assert.Equal(owner, request.Owner);
            Assert.Empty(request.Request.Tools);
            Assert.True(request.Request.DiscardSessionFiles);
        });
        Assert.All(successfulPrompts, prompt => Assert.DoesNotContain("Private excerpt.", prompt));
        Assert.True(cancellationAccepted);
        Assert.True(failedClaim);
        Assert.Equal(2, agent.Requests.Count);
        foreach (var (detail, status) in new[] { (cancelledDetail, WorkItemStatus.Cancelled), (failedDetail, WorkItemStatus.Failed) })
        {
            Assert.Equal(status, detail.Run.Status);
            Assert.Null(detail.Result);
            Assert.Equal(successful.Result.Text, detail.LastSuccessful!.Text);
        }
        Assert.Equal(url, Assert.Single(Assert.Single(digest!.Developments).Sources).Url);
        Assert.Empty(otherRuns.Runs);
        Assert.False(otherCancelled);
    }

    private static ServiceProvider BuildServices(IDbContextFactory<TayOsDbContext> factory, FakeAgent agent,
        Action<HostApplicationBuilder>? configure = null)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration["AgentRuns:AllowHostedInference"] = "true";
        var services = builder.Services;
        services.AddLogging();
        services.AddOwnerChanges();
        services.AddTaylorOsExecutionScopes();
        builder.TayOs.AddSystemDbContextFactory();
        services.AddSingleton<ITransientFailureDetector, TransientDatabaseFailureDetector>();
        services.AddSingleton(factory);
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddSingleton<IAgentFactory>(agent);
        builder.TayOs.AddUserCopilot().AllowFakeProviders();
        services.AddTayOsUserHost();
        services.AddTayOsCopilotSessions();
        services.AddJobSystemStore();
        builder.AddSharedCache();
        builder.TayOs.AddJobs();
        configure?.Invoke(builder);
        services.AddJobTestUser();
        return services.BuildServiceProvider();
    }

    private sealed class FakeAgent : IAgentFactory
    {
        public List<(Guid Owner, AgentRequest Request)> Requests { get; } = [];
        public List<string> Prompts { get; } = [];
        public Func<AgentRequest, Task<string>> Respond { get; set; } = _ => Task.FromResult("Synthetic result.");

        public ValueTask<AIAgent> CreateAsync(Guid ownerId, AgentRequest request, CancellationToken cancellationToken)
        {
            Requests.Add((ownerId, request));
            return ValueTask.FromResult<AIAgent>(new CopilotAgent(request.Name,
                async (prompt, _) =>
                {
                    Prompts.Add(prompt);
                    return new CopilotTurn(await Respond(request), false);
                }, new CopilotSessionErrors()));
        }
    }
}

internal static class NewsAndAgentsTestData
{
    private static IServiceCollection Registrations()
    {
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.TayOs.AddNews().AddAgents();
        return builder.Services;
    }

    internal static async Task<PostgresTestDatabase> CreateNewsAndAgentsMigratedAsync(this PostgresFixture postgres)
    {
        var database = await postgres.CreateAppMigratedAsync();
        try
        {
            await PostgresTestDatabase.ApplyMigrationsAsync(database.CreateNewsAndAgentsContextFactory(), Registrations());
            return database;
        }
        catch
        {
            await database.DisposeAsync();
            throw;
        }
    }

    internal static IDbContextFactory<TayOsDbContext> CreateNewsAndAgentsContextFactory(this PostgresTestDatabase database)
    {
        using var services = Registrations().BuildServiceProvider();
        return database.CreateContextFactory(services.GetServices<IDbModelBuilderPlugin>());
    }
}
