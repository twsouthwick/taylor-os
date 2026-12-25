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
    public async Task NewsDigestRequiresAnApprovedSnapshotAndPreservesTheLastSuccessOnFailure()
    {
        await using var database = await postgres.CreateNewsAndAgentsMigratedAsync();
        var factory = database.CreateNewsAndAgentsContextFactory();
        var users = new AppUserStore(factory, TimeProvider.System);
        var owner = await users.ResolveAsync("https://login.example.test", "news-owner", null, default);
        var other = await users.ResolveAsync("https://login.example.test", "other-owner", null, default);
        var now = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        const string url = "https://news.example.test/story";
        var agent = new FakeAgent();

        await using (var legacy = BuildServices(factory, agent, configure: builder =>
            builder.TayOs.AddJob<DashboardJobPayload, IJobHandler<DashboardJobPayload>>(NewsJobKinds.DigestNews,
                replaySafe: true, lane: ":news", coalescing: JobCoalescing.SameKind, connection: JobConnection.None)))
        {
            await using var scope = await legacy.CreateUserScopeAsync(owner);
            await scope.ServiceProvider.GetRequiredService<IAgentOrchestratorService>().QueueAsync(new("legacy", "news",
                "Refresh News digest", Kind: NewsJobKinds.DigestNews));
        }

        var feed = await NewsTestData.AddFeedAsync(factory, owner, "https://news.example.test/feed", "Synthetic feed");
        await NewsTestData.AddEntryAsync(factory, owner, feed, "public", "Public excerpt.", url, now, privateFeed: false);
        await NewsTestData.AddEntryAsync(factory, owner, feed, "private", "Private excerpt.", url, now, privateFeed: true);

        await using var services = BuildServices(factory, agent, configure: builder =>
        {
            builder.Services.AddSingleton<TimeProvider>(new FakeTimeProvider(now));
            builder.TayOs.AddNews().AddAgents().AddFeatureProvider<IUserFeatureContext, NewsPaneInputs.Link>();
            builder.Services.AddNewsPaneInputs();
        });
        await using var ownerScope = await services.CreateUserScopeAsync(owner);
        var pane = ownerScope.ServiceProvider.GetRequiredService<ITayOsUser>().Features.Get<INewsDigestRuns>()!;
        var history = ownerScope.ServiceProvider.GetRequiredService<IAgentRunHistory>();

        var obsoleteRun = Assert.Single((await history.ListAsync(null, default)).Runs);
        agent.Respond = _ => Task.FromResult("""
            {"developments":[{"conflictingReports":false,"statements":[{"text":"Public excerpt.","articleIds":["a1"]}]}]}
            """);
        using var worker = ActivatorUtilities.CreateInstance<JobWorker>(services);
        Assert.True(await worker.ClaimAndRunAsync(default));
        Assert.False(await worker.ClaimAndRunAsync(default));
        Assert.Equal(WorkItemStatus.Failed, (await history.ReadAsync(obsoleteRun.Id, default))!.Run.Status);
        Assert.Empty(agent.Requests);

        var run = (await pane.StartAsync(default)).Job!;
        Assert.Equal(run.Id, (await pane.StartAsync(default)).Job!.Id);
        await using (var db = new OwnerContexts(factory).CreateDbContext(owner))
        {
            var id = Guid.Parse(run.Id);
            var saved = await db.Jobs.AsNoTracking().SingleAsync(job => job.Id == id);
            Assert.NotNull(saved.ProtectedInput);
            Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<DashboardJobPayload>(saved.Payload));
        }
        Assert.True(await worker.ClaimAndRunAsync(default));
        Assert.False(await worker.ClaimAndRunAsync(default));
        var successful = (await history.ReadAsync(Guid.Parse(run.Id), default))!;
        Assert.Equal(("News digest", "1", "Dashboard", WorkItemStatus.Completed),
            (successful.Run.Definition, successful.Run.Revision, successful.Run.Trigger, successful.Run.Status));
        Assert.Equal("Public excerpt.", successful.Result!.Text);
        Assert.Equal(new AgentRunSource("news.example.test", url), Assert.Single(successful.Result.Sources));
        Assert.All(agent.Requests, request =>
        {
            Assert.Equal(owner, request.Owner);
            Assert.Empty(request.Request.Tools);
            Assert.True(request.Request.DiscardSessionFiles);
        });
        Assert.All(agent.Prompts, prompt => Assert.DoesNotContain("Private excerpt.", prompt));

        var cancelled = Guid.Parse((await pane.StartAsync(default)).Job!.Id);
        Assert.True(await history.CancelAsync(cancelled, default));
        var failed = Guid.Parse((await pane.StartAsync(default)).Job!.Id);
        agent.Respond = _ => Task.FromResult("Not a digest.");
        Assert.True(await worker.ClaimAndRunAsync(default));
        Assert.Equal(2, agent.Requests.Count);
        foreach (var (id, status) in new[] { (cancelled, WorkItemStatus.Cancelled), (failed, WorkItemStatus.Failed) })
        {
            var detail = (await history.ReadAsync(id, default))!;
            Assert.Equal(status, detail.Run.Status);
            Assert.Null(detail.Result);
            Assert.Equal(successful.Result.Text, detail.LastSuccessful!.Text);
        }
        var digest = await ownerScope.ServiceProvider.GetRequiredService<INewsGroupedDigestReader>().ReadLatestAsync(default);
        Assert.Equal(url, Assert.Single(Assert.Single(digest!.Developments).Sources).Url);
        await using var otherScope = await services.CreateUserScopeAsync(other);
        var otherHistory = otherScope.ServiceProvider.GetRequiredService<IAgentRunHistory>();
        Assert.Empty((await otherHistory.ListAsync(null, default)).Runs);
        Assert.False(await otherHistory.CancelAsync(Guid.Parse(run.Id), default));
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
        services.AddScoped<IUserDbContextFactory, UserDbContextFactory>();
        services.AddScoped(_ => Substitute.For<IConnectedAccountRevisions>());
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
