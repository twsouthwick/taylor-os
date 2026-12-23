using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Services.News;
using TayOs.Tests.Infrastructure;
using Xunit;
using static TayOs.Tests.NewsRefreshTests;

namespace TayOs.Tests;

[Collection(AppHostCollection.Name)]
public sealed class NewsRefreshSchedulingTests(PostgresFixture postgres)
{
    [PostgresFact]
    public async Task SchedulerCoalescesActiveWorkAndRetriesOnlyFailingSourcesWithBackoff()
    {
        await using var database = await postgres.CreateNewsMigratedAsync();
        var factory = database.CreateNewsContextFactory();
        var owner = await CreateOwnerAsync(factory, "reader");
        var other = await CreateOwnerAsync(factory, "other");
        var healthy = await SeedAsync(factory, owner, "healthy");
        var flaky = await SeedAsync(factory, owner, "flaky");
        await SeedAsync(factory, owner, "paused", paused: true);
        await SeedAsync(factory, other, "other", paused: true);
        var healthyCalls = 0;
        var errorCalls = 0;
        using var fetcher = NewsFeedTests.FakeFetcher((req, _) => Task.FromResult(req.RequestUri!.Host switch
        {
            "healthy.example" => RssResponse($"Healthy {++healthyCalls}", "Saved"),
            "flaky.example" => ++errorCalls < 3 ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : RssResponse("Recovered", "Saved"),
            _ => throw new InvalidOperationException("Paused and other-owner feeds must not be fetched.")
        }));
        await using var services = JobServices(factory, fetcher, TimeSpan.FromMinutes(1)).BuildServiceProvider();
        await using var ownerScope = await services.GetRequiredService<IServiceScopeFactory>()
            .CreateUserScopeAsync(new TestCurrentUser(owner).User);
        var orchestrator = ownerScope.ServiceProvider.GetRequiredService<IAgentOrchestratorService>();
        await using var otherScope = await services.GetRequiredService<IServiceScopeFactory>()
            .CreateUserScopeAsync(new TestCurrentUser(other).User);
        var otherJobs = otherScope.ServiceProvider.GetRequiredService<IAgentOrchestratorService>();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var scheduler = new NewsRefreshScheduler(services.GetRequiredService<IOwnerScopeFactory>(), Options.Create(new NewsRefreshOptions()), clock,
            services.GetRequiredService<ITransientFailureDetector>(), NullLogger<NewsRefreshScheduler>.Instance);
        await Task.WhenAll(scheduler.EnqueueDueAsync(default), scheduler.EnqueueDueAsync(default));
        var work = Assert.Single(await orchestrator.GetAllAsync());
        Assert.True(work.CanCancel);
        Assert.True(work.ReplaySafe);
        Assert.Empty(await otherJobs.GetAllAsync());
        Assert.Equal(work.Id, (await orchestrator.QueueAsync(Request("manual-while-queued"))).Id);

        await using var db = new OwnerContexts(factory).CreateDbContext(owner);
        var first = await db.Jobs.AsNoTracking().SingleAsync();
        using var payload = JsonDocument.Parse(first.Payload);
        Assert.Equal(["OpmlListIds", "SubscriptionIds"], payload.RootElement.EnumerateObject()
            .Select(property => property.Name).Order());
        Assert.Empty(payload.RootElement.GetProperty("OpmlListIds").EnumerateArray());
        Assert.Equal(new[] { healthy, flaky }.Order(), payload.RootElement.GetProperty("SubscriptionIds")
            .EnumerateArray().Select(id => id.GetGuid()).Order());

        var worker = services.GetRequiredService<JobWorker>();
        await worker.StartAsync(default);
        try
        {
            for (var attempt = 1; attempt <= 2; attempt++)
            {
                var failed = await WaitAsync(orchestrator, work.Id,
                    item => item.Status == WorkItemStatus.Queued && item.Message.Contains("Waiting to retry")
                        && Volatile.Read(ref errorCalls) == attempt);
                Assert.Equal((1, 1, 90), (failed.SuccessfulSteps, failed.FailedSteps, failed.PercentComplete));
                Assert.Equal("The feed server returned HTTP 503.", await db.NewsSubscriptions
                    .Where(feed => feed.Id == flaky).Select(feed => feed.RefreshError).SingleAsync());
                Assert.Equal("Healthy 1", await db.NewsEntries.Select(entry => entry.Title).SingleAsync());
                var stored = await db.Jobs.AsNoTracking().SingleAsync();
                var expected = TimeSpan.FromMinutes(attempt);
                Assert.InRange(stored.AvailableAt - stored.UpdatedAt, expected - TimeSpan.FromSeconds(1), expected + TimeSpan.FromSeconds(1));

                clock.Advance(TimeSpan.FromHours(1));
                await scheduler.EnqueueDueAsync(default);
                Assert.Single(await orchestrator.GetAllAsync());
                await db.Jobs.ExecuteUpdateAsync(setters => setters.SetProperty(job => job.AvailableAt, DateTimeOffset.UtcNow));
            }

            var completed = await WaitAsync(orchestrator, work.Id, item => item.IsTerminal);
            Assert.Equal(WorkItemStatus.Completed, completed.Status);
            Assert.Equal((2, 0), (completed.SuccessfulSteps, completed.FailedSteps));
            Assert.Equal(1, healthyCalls);
            Assert.Equal(3, errorCalls);
            Assert.Null(await db.NewsSubscriptions.Where(feed => feed.Id == flaky).Select(feed => feed.RefreshError).SingleAsync());
            Assert.Equal(2, await db.NewsEntries.CountAsync());
            await using var otherDb = new OwnerContexts(factory).CreateDbContext(other);
            Assert.Empty(await otherDb.NewsEntries.ToListAsync());
        }
        finally
        {
            await worker.StopAsync(default);
        }
    }

    [PostgresFact]
    public async Task CoalescedRequestAndRetryReplaysReturnTheAcknowledgedJob()
    {
        await using var database = await postgres.CreateNewsMigratedAsync();
        var factory = database.CreateNewsContextFactory();
        var owner = await CreateOwnerAsync(factory, "reader");
        var other = await CreateOwnerAsync(factory, "other");
        await SeedAsync(factory, owner, "alpha");
        using var fetcher = NewsFeedTests.FakeFetcher(_ => throw new InvalidOperationException("No fetches in this test."));
        await using var services = JobServices(factory, fetcher).BuildServiceProvider();
        await using var ownerScope = await services.GetRequiredService<IServiceScopeFactory>()
            .CreateUserScopeAsync(new TestCurrentUser(owner).User);
        var orchestrator = ownerScope.ServiceProvider.GetRequiredService<IAgentOrchestratorService>();
        await using var otherScope = await services.GetRequiredService<IServiceScopeFactory>()
            .CreateUserScopeAsync(new TestCurrentUser(other).User);
        var otherJobs = otherScope.ServiceProvider.GetRequiredService<IAgentOrchestratorService>();
        await using var db = new OwnerContexts(factory).CreateDbContext(owner);

        Task Finish(string id, WorkItemStatus status) => db.Jobs.Where(job => job.Id == Guid.Parse(id))
            .ExecuteUpdateAsync(setters => setters.SetProperty(job => job.Status, status));

        var failed = await orchestrator.QueueAsync(Request("failed"));
        await Finish(failed.Id, WorkItemStatus.Failed);
        var active = await orchestrator.QueueAsync(Request("a"));
        Assert.Equal(active.Id, (await orchestrator.QueueAsync(Request("b"))).Id);
        Assert.Equal(active.Id, (await orchestrator.RetryAsync(failed.Id))?.Id);
        // Another owner's identical request key is independent.
        Assert.NotEqual(active.Id, (await otherJobs.QueueAsync(Request("b"))).Id);

        await Finish(active.Id, WorkItemStatus.Completed);
        Assert.Equal(active.Id, (await orchestrator.QueueAsync(Request("b"))).Id);
        Assert.Equal(active.Id, (await orchestrator.RetryAsync(failed.Id))?.Id);
        Assert.Equal(2, await db.Jobs.CountAsync());

        var fresh = await orchestrator.QueueAsync(Request("c"));
        Assert.NotEqual(active.Id, fresh.Id);
        Assert.Equal(3, await db.Jobs.CountAsync());
    }
}
