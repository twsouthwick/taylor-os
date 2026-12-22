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
    public async Task PrivateFeedAndArticleUseSeparateGrantsAndExpiredArticleAccessStopsRequests()
    {
        const string feedOrigin = "https://private-feed.example";
        const string articleOrigin = "https://private-article.example";
        const string feedToken = "synthetic-feed-grant";
        const string articleToken = "synthetic-article-grant";
        const string fullText = "A synthetic protected article about a coastal survey. The researchers compared this season's observations with a survey covering the five previous seasons.";
        await using var database = await postgres.CreateAppMigratedAsync();
        var factory = await CreateRssContextFactoryAsync(database);
        var owner = await new AppUserStore(factory, new FakeTimeProvider()).ResolveAsync("https://login.example.test", "subscriber", null, default);
        var feedRequests = 0;
        var articleRequests = 0;
        using var fetcher = NewsFeedTests.FakeFetcher((request, _) =>
        {
            var origin = request.RequestUri!.GetLeftPart(UriPartial.Authority);
            if (origin == feedOrigin)
            {
                var item = Interlocked.Increment(ref feedRequests);
                Assert.Equal(feedToken, request.Headers.Authorization?.Parameter);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"""
                        <rss version="2.0"><channel><title>Private fixture</title><link>{feedOrigin}/</link><description>Sample</description>
                        <item><title>Story {item}</title><guid>story-{item}</guid><link>{articleOrigin}/story-{item}</link>
                        <description>Excerpt {item}</description></item></channel></rss>
                        """)
                });
            }

            Assert.Equal(articleOrigin, origin);
            Assert.Equal(articleToken, request.Headers.Authorization?.Parameter);
            return Task.FromResult(Interlocked.Increment(ref articleRequests) == 1
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"<article><p>{fullText}</p></article>", System.Text.Encoding.UTF8, "text/html")
                }
                : new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent(articleToken) });
        });
        var logger = new RecordingWorkerLogger();
        await using var services = JobServices(factory, fetcher).AddSingleton<ILogger<JobWorker>>(logger).BuildServiceProvider();
        var settings = services.For<NewsCredentialStore>(owner);
        var subscriptions = new NewsSubscriptionStore(new OwnerContexts(factory).For(owner));
        Assert.True(await settings.SaveAsync(null, new Uri(feedOrigin + "/feed"), NewsCredentialUse.Feed,
            feedOrigin, new(NewsCredentialScheme.Bearer, null, feedToken), default));
        var subscription = Assert.Single(await subscriptions.ListAsync()).Id;
        Assert.True(await settings.SaveAsync(subscription, null, NewsCredentialUse.Article, articleOrigin,
            new(NewsCredentialScheme.Bearer, null, articleToken), default));

        await using var ownerScope = await services.GetRequiredService<IServiceScopeFactory>()
            .CreateUserScopeAsync(new TestCurrentUser(owner).User);
        var orchestrator = ownerScope.ServiceProvider.GetRequiredService<IAgentOrchestratorService>();
        var worker = services.GetRequiredService<JobWorker>();
        await worker.StartAsync(default);
        try
        {
            await RefreshAsync("first");
            var first = Assert.Single(await subscriptions.ReadDigestAsync(default));
            Assert.Equal(ArticleAvailability.FullArticle, first.ArticleStatus);
            Assert.True(first.FromPrivateFeed);

            await RefreshAsync("expired");
            await RefreshAsync("blocked");
            Assert.Equal(2, articleRequests);
            var access = Assert.Single(await settings.ListAsync(default), row => row.Use == NewsCredentialUse.Article);
            Assert.Equal(NewsCredentialStatus.SignInRequired, access.Status);
            var digest = await subscriptions.ReadDigestAsync(default);
            Assert.Equal(3, digest.Count);
            Assert.All(digest, item =>
            {
                Assert.Equal(("Feed excerpt only", NewsCredentialStore.ExpiredExcerptReason), (item.StatusLabel, item.ArticleReason));
                Assert.StartsWith("Excerpt", item.Excerpt);
            });
            Assert.DoesNotContain(feedToken, JsonSerializer.Serialize(digest));
            Assert.DoesNotContain(articleToken, JsonSerializer.Serialize(digest));
        }
        finally
        {
            await worker.StopAsync(default);
        }

        async Task RefreshAsync(string run)
        {
            var job = await orchestrator.QueueAsync(Request(run));
            var outcome = await WaitAsync(orchestrator, job.Id, item => item.IsTerminal);
            var feed = Assert.Single(await subscriptions.ListAsync());
            Assert.True(outcome.Status == WorkItemStatus.Completed, $"{outcome.Message} {feed.RefreshError}");
            Assert.DoesNotContain(feedToken, JsonSerializer.Serialize(outcome));
            Assert.DoesNotContain(articleToken, JsonSerializer.Serialize(outcome));
            Assert.DoesNotContain(feedToken, string.Join(" ", logger.Messages));
            Assert.DoesNotContain(articleToken, string.Join(" ", logger.Messages));
        }
    }

    private sealed class RecordingWorkerLogger : ILogger<JobWorker>
    {
        internal ConcurrentQueue<string> Messages { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Enqueue(formatter(state, exception));
    }

    [PostgresFact]
    public async Task ConditionalRefreshBackfillsArticles()
    {
        await using var database = await postgres.CreateAppMigratedAsync();
        var factory = await CreateRssContextFactoryAsync(database);
        var owner = await CreateOwnerAsync(factory, "reader");
        var subscription = await SeedAsync(factory, owner, "reader");
        var contexts = new OwnerContexts(factory);
        var now = DateTimeOffset.UtcNow;
        const string articleText = "The coastal survey tracked changes in nesting grounds for a third year. Volunteers collected observations from every site in the program.";
        const string articleLink = "https://article.example/story";
        var feedUrl = "https://reader.example/feed?synthetic=only";

        await using var db = contexts.CreateDbContext(owner);
        db.NewsEntries.Add(new NewsEntry
        {
            OwnerId = owner, SubscriptionId = subscription, Key = "pending", ContentHash = "existing",
            Title = "Pending article", FeedTitle = "Reader feed", FirstSeenAtUtc = now,
            Url = articleLink, Excerpt = "Feed teaser"
        });
        await db.SaveChangesAsync();

        var articleRequests = 0;
        var feedRequests = 0;
        using var fetcher = NewsFeedTests.FakeFetcher((request, _) =>
        {
            if (request.RequestUri!.AbsoluteUri == articleLink)
            {
                articleRequests++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"<article><h1>Publisher title</h1><p>{articleText}</p></article>",
                        System.Text.Encoding.UTF8, "text/html")
                });
            }
            Assert.Equal(feedUrl, request.RequestUri.AbsoluteUri);
            if (++feedRequests == 1)
            {
                Assert.Empty(request.Headers.IfNoneMatch);
                return Task.FromResult(RssResponse("Pending article", "Feed teaser"));
            }
            Assert.Equal("\"v1\"", Assert.Single(request.Headers.IfNoneMatch).Tag);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotModified));
        });
        await using var services = JobServices(factory, fetcher).BuildServiceProvider();
        await using var ownerScope = await services.GetRequiredService<IServiceScopeFactory>()
            .CreateUserScopeAsync(new TestCurrentUser(owner).User);
        var resolver = ownerScope.ServiceProvider.GetRequiredService<IFeedSourceResolver>();
        var source = Assert.IsAssignableFrom<IFeedSource>(await resolver.GetAsync(subscription, default));
        var read = await source.Features.GetRequiredFeature<IFeedEntriesFeature>().ReadAsync(default);
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await db.ApplyFeedStateAsync(read.StateUpdate, complete: true, default);
            await db.SaveChangesAsync();
            await tx.CommitAsync();
        }
        var orchestrator = ownerScope.ServiceProvider.GetRequiredService<IAgentOrchestratorService>();
        var worker = services.GetRequiredService<JobWorker>();
        await worker.StartAsync(default);
        try
        {
            var job = await orchestrator.QueueAsync(Request("backfill"));
            Assert.Equal(WorkItemStatus.Completed, (await WaitAsync(orchestrator, job.Id, item => item.IsTerminal)).Status);
            Assert.Equal(1, articleRequests);
            Assert.Equal(2, feedRequests);
            var pending = await db.NewsEntries.AsNoTracking().SingleAsync(entry => entry.Key == "pending");
            Assert.Equal(ArticleAvailability.FullArticle, pending.ArticleStatus);
            Assert.Equal(articleText, pending.ReadArticle().SummaryInput(pending.Excerpt));
            Assert.Equal("Publisher title", pending.ArticleTitle);
            var digest = await new NewsSubscriptions(new NewsSubscriptionStore(contexts.For(owner)),
                ownerScope.ServiceProvider.GetRequiredService<FeedSourceBinder>(),
                new NewsOpmlListStore(contexts.For(owner), TimeProvider.System), TestUsers.User(owner)).ReadDigestAsync(default);
            Assert.Equal("Full article", digest[0].StatusLabel);
            Assert.Equal("Feed teaser", digest[0].Excerpt);
        }
        finally
        {
            await worker.StopAsync(default);
        }
    }

    [PostgresFact]
    public async Task ReplayAndConditionalRefreshKeepStableEntriesPerSubscription()
    {
        await using var database = await postgres.CreateAppMigratedAsync();
        var factory = await CreateRssContextFactoryAsync(database);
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
        await using var ownerScope = await services.GetRequiredService<IServiceScopeFactory>()
            .CreateUserScopeAsync(new TestCurrentUser(owner).User);
        var orchestrator = ownerScope.ServiceProvider.GetRequiredService<IAgentOrchestratorService>();
        var work = await orchestrator.QueueAsync(Request("initial"));
        Assert.Equal(work.Id, (await orchestrator.QueueAsync(Request("initial"))).Id);

        await using var claimScope = await services.GetRequiredService<IServiceScopeFactory>().CreateSystemScopeAsync();
        var firstAttempt = Assert.IsType<JobSnapshot>(await claimScope.ServiceProvider.GetRequiredService<IJobClaimStore>().ClaimAsync(default));
        await using (var scope = await services.GetRequiredService<IServiceScopeFactory>()
            .CreateUserScopeAsync(TestUsers.Identity(firstAttempt.OwnerId)))
        {
            var handler = scope.ServiceProvider.GetRequiredService<IJobHandler<NewsRefreshPayload>>();
            await handler.RunAsync(JsonSerializer.Deserialize<NewsRefreshPayload>(firstAttempt.Payload)!,
                TestUsers.Execution(firstAttempt, claimScope.ServiceProvider.GetRequiredService<IJobLeaseStore>()), default);
        }

        await using var db = new OwnerContexts(factory).CreateDbContext(owner);
        var original = await db.NewsEntries.AsNoTracking().ToListAsync();
        Assert.Equal(2, original.Count);
        Assert.Single(original.Select(entry => entry.Key).Distinct());
        var originalAlpha = Assert.Single(original, entry => entry.SubscriptionId == alpha);

        // Simulate process loss after saving both feeds but before finalizing the job.
        await db.Jobs.Where(job => job.Id == firstAttempt.Id).ExecuteUpdateAsync(setters =>
            setters.SetProperty(job => job.LeaseUntil, DateTimeOffset.UtcNow - TimeSpan.FromMinutes(1)));
        var worker = services.GetRequiredService<JobWorker>();
        await worker.StartAsync(default);
        try
        {
            var replayed = await WaitAsync(orchestrator, work.Id, item => item.IsTerminal);
            Assert.Equal(WorkItemStatus.Completed, replayed.Status);
            Assert.Equal(2, replayed.SuccessfulSteps);
            Assert.Equal(2, calls);
            Assert.Equal(2, await db.Jobs.Where(job => job.Id == firstAttempt.Id).Select(job => job.Attempts).SingleAsync());

            var unchanged = await orchestrator.QueueAsync(Request("unchanged"));
            unchanged = await WaitAsync(orchestrator, unchanged.Id, item => item.IsTerminal);
            Assert.Equal("No new or updated news.", unchanged.Message);
            Assert.Equal(4, calls); // Alpha returned 304; Beta sent the same bytes again.
            Assert.Equal(originalAlpha.ContentHash, await db.NewsEntries.Where(entry => entry.SubscriptionId == alpha)
                .Select(entry => entry.ContentHash).SingleAsync());

            var changed = await orchestrator.QueueAsync(Request("changed"));
            changed = await WaitAsync(orchestrator, changed.Id, item => item.IsTerminal);
            Assert.Equal("1 new or updated news entry.", changed.Message);
            Assert.Equal(2, await db.NewsEntries.CountAsync());
            var updated = await db.NewsEntries.AsNoTracking().SingleAsync(entry => entry.SubscriptionId == alpha);
            Assert.Equal((originalAlpha.Key, originalAlpha.FirstSeenAtUtc, "Revised", "Changed"),
                (updated.Key, updated.FirstSeenAtUtc, updated.Title, updated.Excerpt));
            Assert.NotEqual(originalAlpha.ContentHash, updated.ContentHash);
        }
        finally
        {
            await worker.StopAsync(default);
        }
    }

    internal static void AddQueueServices(IServiceCollection services, IDbContextFactory<TayOsDbContext> factory)
    {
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
        services.AddHybridCache();
        services.AddSingleton<ISharedCache, SharedCache>();
        services.AddSingleton(factory);
        services.AddSingleton<OwnerContexts>();
        services.AddScoped<IUserDbContextFactory, UserDbContextFactory>();
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddSingleton(new ProtectedCache(new EphemeralDataProtectionProvider()));
        services.TryAddSingleton(TimeProvider.System);
        services.AddOwnerChanges();
        TestFeedSources.Register(services);
        services.AddTaylorOsExecutionScopes();
        services.AddJobTestUser();
        services.AddScoped<IUserDbContextFactory, UserDbContextFactory>();
        services.AddSingleton(JobRegistration.For<NewsRefreshPayload>(NewsJobKinds.RefreshNews, replaySafe: true)
            with { Lane = ":news", Coalescing = JobCoalescing.SameKindOrFinishedSinceDue, Connection = JobConnection.None });
        services.AddOptions<JobRunnerOptions>();
    }

    internal static IServiceCollection JobServices(IDbContextFactory<TayOsDbContext> factory, PublicHttpFetcher fetcher, TimeSpan? delay = null)
    {
        var services = new ServiceCollection();
        AddQueueServices(services, factory);
        services.AddSingleton(TimeProvider.System);
        services.AddScoped<INewsRefreshStore, NewsRefreshStore>();
        services.AddScoped<NewsCredentialStore>();
        services.AddScoped<INewsFetchCredentials>(provider => provider.GetRequiredService<NewsCredentialStore>());
        services.AddSingleton<NewsFetchCancellation>();
        services.AddSingleton(fetcher);
        services.AddSingleton<IArticleReader, ArticleReader>();
        NewsRefreshJobHandler.AddServices(services);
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

    internal static async Task<IDbContextFactory<TayOsDbContext>> CreateRssContextFactoryAsync(PostgresTestDatabase database)
    {
        var registrations = new ServiceCollection();
        TestFeedSources.Register(registrations);
        using var services = registrations.BuildServiceProvider();
        var factory = database.CreateContextFactory(services.GetServices<IDbModelBuilderPlugin>());
        await PostgresTestDatabase.ApplyMigrationsAsync(factory, registrations);
        return factory;
    }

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

    internal static async Task<WorkItemProgress> WaitAsync(IAgentOrchestratorService orchestrator, string id,
        Func<WorkItemProgress, bool> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        WorkItemProgress? latest = null;
        while (!timeout.IsCancellationRequested)
        {
            latest = await orchestrator.GetByIdAsync(id);
            if (latest is not null && predicate(latest))
            {
                return latest;
            }
            await Task.Delay(40);
        }
        throw new TimeoutException($"News job did not reach the expected state: {latest?.Status}: {latest?.Message}");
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
