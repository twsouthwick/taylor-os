using Microsoft.AspNetCore.Http.Features;
using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using TayOs.Components.Panes.News;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Services.News;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Collection(AppHostCollection.Name)]
public sealed class NewsRefreshTests(PostgresFixture postgres)
{
    [PostgresFact]
    public async Task AReplayedRefreshAndLaterConditionalRefreshesKeepOneStableEntryPerFeed()
    {
        // Arrange
        await using var database = await postgres.CreateNewsMigratedAsync();
        var factory = database.CreateNewsContextFactory();
        var owner = await CreateOwnerAsync(factory, "reader");
        var alpha = await SeedAsync(factory, owner, "alpha");
        await SeedAsync(factory, owner, "beta");
        var calls = 0;
        using var fetcher = NewsFeedTests.FakeFetcher((req, _) =>
        {
            calls++;
            var response = RssResponse("Original", "Excerpt");
            if (calls > 2)
            {
                Assert.Equal("\"v1\"", Assert.Single(req.Headers.IfNoneMatch).Tag);
                Assert.Equal(Modified, req.Headers.IfModifiedSince);
                if (req.RequestUri!.Host == "alpha.example")
                {
                    response.Dispose();
                    response = calls <= 4 ? new HttpResponseMessage(HttpStatusCode.NotModified) : RssResponse("Revised", "Changed");
                }
            }
            return Task.FromResult(response);
        });
        await using var services = JobServices(factory, fetcher).BuildServiceProvider();
        await using var user = await services.OpenNewsUserAsync(owner);
        var orchestrator = user.Jobs;
        var work = await orchestrator.QueueAsync(Request("initial"));
        Assert.Equal(work.Id, (await orchestrator.QueueAsync(Request("initial"))).Id);

        await using var claimScope = await services.GetRequiredService<IServiceScopeFactory>().CreateSystemScopeAsync();
        var firstAttempt = Assert.IsType<JobSnapshot>(await claimScope.ServiceProvider.GetRequiredService<IJobClaimStore>().ClaimAsync(default));
        await using (var workerUser = await services.OpenNewsUserAsync(firstAttempt.OwnerId))
        {
            var handler = claimScope.ServiceProvider.GetRequiredService<IJobHandler<NewsRefreshPayload>>();
            await handler.RunAsync(JsonSerializer.Deserialize<NewsRefreshPayload>(firstAttempt.Payload)!,
                TestUsers.Execution(firstAttempt, claimScope.ServiceProvider.GetRequiredService<IJobLeaseStore>(),
                    user: workerUser), default);
        }

        await using var db = new OwnerContexts(factory).CreateDbContext(owner);
        var original = await db.NewsEntries.AsNoTracking().ToListAsync();
        Assert.Equal(2, original.Count);
        Assert.Single(original.Select(entry => entry.Key).Distinct());
        var originalAlpha = Assert.Single(original, entry => entry.SubscriptionId == alpha);
        Assert.Equal("F98C3F19CCE6EB42DB8EF610F81DCD568E9FA1D5A783477ABEDBAE94CFD6CDBB", originalAlpha.ContentHash);

        // Simulate process loss after saving both feeds but before finalizing the job.
        await db.Jobs.Where(job => job.Id == firstAttempt.Id).ExecuteUpdateAsync(setters =>
            setters.SetProperty(job => job.LeaseUntil, DateTimeOffset.UtcNow - TimeSpan.FromMinutes(1)));
        await using var worker = await StartWorkerAsync(services);
        var replayed = await WaitAsync(user, work.Id, item => item.IsTerminal);
        Assert.Equal(WorkItemStatus.Completed, replayed.Status);
        Assert.Equal(2, replayed.SuccessfulSteps);
        Assert.Equal(2, calls);
        Assert.Equal(2, await db.Jobs.Where(job => job.Id == firstAttempt.Id).Select(job => job.Attempts).SingleAsync());

        var unchanged = await orchestrator.QueueAsync(Request("unchanged"));
        unchanged = await WaitAsync(user, unchanged.Id, item => item.IsTerminal);
        Assert.Equal("No new or updated news.", unchanged.Message);
        Assert.Equal(4, calls); // Alpha returned 304; Beta sent the same bytes again.
        Assert.Equal(originalAlpha.ContentHash, await db.NewsEntries.Where(entry => entry.SubscriptionId == alpha)
            .Select(entry => entry.ContentHash).SingleAsync());

        // Act
        var changed = await orchestrator.QueueAsync(Request("changed"));
        changed = await WaitAsync(user, changed.Id, item => item.IsTerminal);

        // Assert
        Assert.Equal("1 new or updated news entry.", changed.Message);
        Assert.Equal(2, await db.NewsEntries.CountAsync());
        var updated = await db.NewsEntries.AsNoTracking().SingleAsync(entry => entry.SubscriptionId == alpha);
        Assert.Equal((originalAlpha.Key, originalAlpha.FirstSeenAtUtc, "Revised", "Changed"),
            (updated.Key, updated.FirstSeenAtUtc, updated.Title, updated.Excerpt));
        Assert.NotEqual(originalAlpha.ContentHash, updated.ContentHash);
    }

    /// <summary>Starts the job worker and stops it when disposed.</summary>
    internal static async Task<IAsyncDisposable> StartWorkerAsync(IServiceProvider services)
    {
        var worker = services.GetRequiredService<JobWorker>();
        await worker.StartAsync(default);
        return new RunningWorker(worker);
    }

    private sealed class RunningWorker(JobWorker worker) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await worker.StopAsync(default);
    }

    internal static void AddQueueServices(IServiceCollection services, IDbContextFactory<TayOsDbContext> factory)
    {
        // News's links go before AddJobs so refreshes prove they don't depend on registration order.
        TestFeedSources.Register(services);
        var host = Host.CreateEmptyApplicationBuilder(null);
        foreach (var descriptor in services.ToArray())
        {
            host.Services.Add(descriptor);
        }

        host.TayOs.AddSystemDbContextFactory().AddJobs();
        services.Clear();
        foreach (var descriptor in host.Services)
        {
            services.Add(descriptor);
        }

        services.AddLogging();
        services.AddSingleton<ITransientFailureDetector, TransientDatabaseFailureDetector>();
        services.AddSingleton<ISharedCache, PassThroughSharedCache>();
        services.AddSingleton(factory);
        services.AddSingleton<OwnerContexts>();
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddSingleton(new ProtectedCache(new EphemeralDataProtectionProvider()));
        services.TryAddSingleton(TimeProvider.System);
        services.AddOwnerChanges();
        services.AddTaylorOsExecutionScopes();
        services.AddJobTestUser();
        services.AddSingleton(JobRegistration.For<NewsRefreshPayload>(NewsJobKinds.RefreshNews, replaySafe: true)
            with { Lane = ":news", Coalescing = JobCoalescing.SameKindOrFinishedSinceDue, Connection = JobConnection.None });
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IJobAdmissionPolicy, NewsRefreshAdmission>());
        services.AddOptions<JobRunnerOptions>();
    }

    internal static IServiceCollection JobServices(IDbContextFactory<TayOsDbContext> factory, PublicHttpFetcher fetcher, TimeSpan? delay = null)
    {
        var services = new ServiceCollection();
        AddQueueServices(services, factory);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<NewsFetchCancellation>();
        services.AddSingleton(fetcher);
        services.AddSingleton<IArticleReader, ArticleReader>();
        NewsRefreshJobHandler.AddServices(services);
        services.AddSingleton<JobDispatchCycle>();
        services.AddSingleton<JobWorker>();
        services.Configure<JobRunnerOptions>(options =>
        {
            options.PollInterval = TimeSpan.FromMilliseconds(20);
            options.RetryDelay = delay ?? TimeSpan.FromMilliseconds(100);
        });
        return services;
    }

    internal static Task<Guid> CreateOwnerAsync(IDbContextFactory<TayOsDbContext> factory, string name) =>
        new AppUserStore(factory, TimeProvider.System).ResolveAsync("https://login.example.test", name, null, default);

    internal static Task<List<RssStateRow>> ReadRssStatesAsync(TayOsDbContext db) =>
        db.Database.SqlQuery<RssStateRow>($"""
            SELECT "OwnerId", "SubscriptionId", "OpmlListId", "ETag", "ValidatorUrl", "CredentialRevision"
            FROM rss.rss_feed_state WHERE "OwnerId" = {db.CurrentOwnerId}
            """).ToListAsync();

    internal sealed record RssStateRow(Guid OwnerId, Guid? SubscriptionId, Guid? OpmlListId, string? ETag,
        string ValidatorUrl, Guid CredentialRevision);

    internal static async Task<Guid> SeedAsync(IDbContextFactory<TayOsDbContext> factory, Guid owner, string name, bool paused = false)
    {
        await using var db = new OwnerContexts(factory).CreateDbContext(owner);
        var feed = new NewsSubscription { OwnerId = owner, Title = name, FeedUrl = $"https://{name}.example/feed?synthetic=only", IsPaused = paused };
        db.NewsSubscriptions.Add(feed);
        await db.SaveChangesAsync();
        return feed.Id;
    }

    internal static TabWorkRequest Request(string id) =>
        new(id, "news", "Refresh news feeds", Kind: NewsJobKinds.RefreshNews);

    /// <summary>Waits for a job state, rereading it each time the owner's jobs change rather than polling.</summary>
    internal static async Task<WorkItemProgress> WaitAsync(ITayOsUser user, string id, Func<WorkItemProgress, bool> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        WorkItemProgress? latest = null;
        try
        {
            while (true)
            {
                // Watch before reading, so a change that commits during the read still wakes the wait.
                var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var registration = user.Changes.Watch(ChangeTopic.Jobs)
                    .RegisterChangeCallback(state => ((TaskCompletionSource)state!).TrySetResult(), changed);
                latest = await user.Jobs.GetByIdAsync(id, timeout.Token);
                if (latest is not null && predicate(latest))
                {
                    return latest;
                }
                await changed.Task.WaitAsync(timeout.Token);
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            throw new TimeoutException($"News job did not reach the expected state: {latest?.Status}: {latest?.Message}");
        }
    }

    private static readonly DateTimeOffset Modified = new(2026, 12, 16, 8, 0, 0, TimeSpan.Zero);

    internal static HttpResponseMessage RssResponse(string title, string excerpt) => new(HttpStatusCode.OK)
    {
        Content = new StringContent($"""
            <rss version="2.0"><channel><title>Synthetic</title><link>https://publisher.example/</link><description>Fixture</description>
              <item><guid>same-id</guid><title>{title}</title><description>{excerpt}</description></item>
            </channel></rss>
            """) { Headers = { LastModified = Modified } },
        Headers = { ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"v1\"") }
    };
}
