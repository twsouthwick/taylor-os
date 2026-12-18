using System.Collections.Concurrent;
using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Bunit;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TayOs.Components.Panes;
using TayOs.Components.Panes.News;
using TayOs.Components.Panes.Workstreams;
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
        var factory = database.CreateContextFactory();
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
        var settings = services.GetRequiredService<NewsCredentialStore>();
        var subscriptions = new NewsSubscriptionStore(new OwnerScopedDbContextFactory(factory), TimeProvider.System);
        Assert.True(await settings.SaveAsync(owner, null, new Uri(feedOrigin + "/feed"), NewsCredentialUse.Feed,
            feedOrigin, new(NewsCredentialScheme.Bearer, null, feedToken), default));
        var subscription = Assert.Single(await subscriptions.ListAsync(owner)).Id;
        Assert.True(await settings.SaveAsync(owner, subscription, null, NewsCredentialUse.Article, articleOrigin,
            new(NewsCredentialScheme.Bearer, null, articleToken), default));

        var orchestrator = services.GetRequiredService<IAgentOrchestratorService>();
        var worker = services.GetRequiredService<JobWorker>();
        await worker.StartAsync(default);
        try
        {
            await RefreshAsync("first");
            var first = Assert.Single(await subscriptions.ReadDigestAsync(owner, default));
            Assert.Equal(ArticleAvailability.FullArticle, first.ArticleStatus);
            Assert.True(first.FromPrivateFeed);

            await RefreshAsync("expired");
            await RefreshAsync("blocked");
            Assert.Equal(2, articleRequests);
            var access = Assert.Single(await settings.ListAsync(owner, default), row => row.Use == NewsCredentialUse.Article);
            Assert.Equal(NewsCredentialStatus.SignInRequired, access.Status);
            var digest = await subscriptions.ReadDigestAsync(owner, default);
            Assert.Equal(3, digest.Count);
            Assert.All(digest, item =>
            {
                Assert.Equal("Sign-in required", item.StatusLabel);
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
            var job = await orchestrator.QueueAsync(owner, Request(run));
            var outcome = await WaitAsync(orchestrator, owner, job.Id, item => item.IsTerminal);
            var feed = Assert.Single(await subscriptions.ListAsync(owner));
            Assert.True(outcome.Status == WorkItemStatus.Completed, $"{outcome.Message} {feed.RefreshError}");
            Assert.DoesNotContain(feedToken, JsonSerializer.Serialize(outcome));
            Assert.DoesNotContain(articleToken, JsonSerializer.Serialize(outcome));
            Assert.DoesNotContain(feedToken, string.Join(" ", logger.Messages));
            Assert.DoesNotContain(articleToken, string.Join(" ", logger.Messages));
        }
    }

    [PostgresFact]
    public async Task FollowedOpmlListKeepsItsFeedsInSyncWithoutTouchingDirectFeeds()
    {
        const string listUrl = "https://lists.example/reading.opml";
        const string direct = "https://direct.example/feed";
        await using var database = await postgres.CreateAppMigratedAsync();
        var factory = database.CreateContextFactory();
        var owner = await CreateOwnerAsync(factory, "reader");
        var other = await CreateOwnerAsync(factory, "other");
        string[] listed = ["https://alias.example/feed", direct];
        var listIsValid = true;
        var failSecondFeed = false;
        var listEtag = "\"v1\"";
        var sendNotModified = false;
        using var fetcher = NewsFeedTests.FakeFetcher((request, _) =>
        {
            var uri = request.RequestUri!;
            if (uri.AbsoluteUri == listUrl)
            {
                if (sendNotModified)
                {
                    Assert.Equal(listEtag, Assert.Single(request.Headers.IfNoneMatch).Tag);
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotModified));
                }

                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(!listIsValid ? "<html>maintenance</html>" : $"""
                        <opml version="2.0"><head><title>Reading list</title></head><body>
                        {string.Concat(listed.Select(url => $"<outline xmlUrl=\"{url}\"/>"))}
                        </body></opml>
                        """)
                };
                response.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue(listEtag);
                return Task.FromResult(response);
            }

            if (uri.AbsoluteUri == "https://alias.example/feed")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.MovedPermanently)
                {
                    Headers = { Location = new Uri("https://first.example/feed") }
                });
            }
            if (uri.AbsoluteUri == "https://second.example/feed" && failSecondFeed)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            }
            return Task.FromResult(Rss(uri.Host, "Excerpt"));
        });
        await using var services = JobServices(factory, fetcher).BuildServiceProvider();
        var contexts = new OwnerScopedDbContextFactory(factory);
        var subscriptions = new NewsSubscriptions(new NewsSubscriptionStore(contexts, TimeProvider.System), fetcher,
            new NewsOpmlListStore(contexts, TimeProvider.System));
        Assert.True(await subscriptions.AddAsync(owner, direct));
        Assert.True(await subscriptions.FollowOpmlAsync(owner, listUrl));
        Assert.False(await subscriptions.FollowOpmlAsync(owner, listUrl));
        Assert.Empty(await subscriptions.ListOpmlAsync(other));
        var list = Assert.Single(await subscriptions.ListOpmlAsync(owner));
        Assert.Equal("Reading list", list.Title);

        var orchestrator = services.GetRequiredService<IAgentOrchestratorService>();
        var worker = services.GetRequiredService<JobWorker>();
        await worker.StartAsync(default);
        try
        {
            await RefreshAsync("first");
            var feeds = await subscriptions.ListAsync(owner);
            Assert.Null(Assert.Single(feeds, feed => feed.FeedUrl == direct).OpmlListId);
            var first = Assert.Single(feeds, feed => feed.FeedUrl == "https://first.example/feed");
            Assert.Equal((list.Id, "Reading list"), (first.OpmlListId, first.Group));
            Assert.NotNull(first.LastSuccessfulRefreshAtUtc);
            Assert.False(await subscriptions.RemoveAsync(owner, first.Id));
            Assert.Equal(NewsEditResult.Updated,
                await subscriptions.EditAsync(owner, first.Id, first.Version, "My first feed", "Mine", false));

            listEtag = "\"v2\"";
            await RefreshAsync("unchanged-content-new-etag");
            await using (var db = contexts.CreateDbContext(owner))
            {
                Assert.Equal(listEtag, await db.NewsOpmlLists.Where(item => item.Id == list.Id).Select(item => item.ETag).SingleAsync());
            }
            sendNotModified = true;
            await RefreshAsync("not-modified-list");
            sendNotModified = false;
            var edited = Assert.Single(await subscriptions.ListAsync(owner), feed => feed.Id == first.Id);
            Assert.Equal(("My first feed", "Mine"), (edited.Title, edited.Group));

            listed = ["https://first.example/feed", direct];
            await RefreshAsync("canonical-redirect");
            var canonical = Assert.Single(await subscriptions.ListAsync(owner), feed => feed.Id == first.Id);
            Assert.Equal(("My first feed", "Mine", "https://first.example/feed"),
                (canonical.Title, canonical.Group, canonical.FeedUrl));
            await using (var db = contexts.CreateDbContext(owner))
            {
                Assert.Equal("https://first.example/feed", await db.NewsSubscriptions
                    .Where(feed => feed.Id == first.Id).Select(feed => feed.OpmlEntryUrl).SingleAsync());
            }

            listed = ["https://second.example/feed", direct];
            failSecondFeed = true;
            await RefreshAsync("pending-addition");
            feeds = await subscriptions.ListAsync(owner);
            Assert.Contains(feeds, feed => feed.Id == first.Id);
            Assert.Contains(feeds, feed => feed.FeedUrl == direct);
            Assert.DoesNotContain(feeds, feed => feed.FeedUrl == "https://second.example/feed");
            Assert.NotNull(Assert.Single(await subscriptions.ListOpmlAsync(owner)).SyncError);

            failSecondFeed = false;
            await RefreshAsync("changed");
            feeds = await subscriptions.ListAsync(owner);
            Assert.Equal([direct, "https://second.example/feed"], feeds.Select(feed => feed.FeedUrl).Order());
            Assert.Contains(await subscriptions.ReadDigestAsync(owner, default), entry => entry.SubscriptionId == first.Id);

            listIsValid = false;
            await RefreshAsync("broken");
            Assert.Equal(2, (await subscriptions.ListAsync(owner)).Count);
            Assert.NotNull(Assert.Single(await subscriptions.ListOpmlAsync(owner)).SyncError);

            Assert.True(await subscriptions.UnfollowOpmlAsync(owner, list.Id));
            Assert.Equal(direct, Assert.Single(await subscriptions.ListAsync(owner)).FeedUrl);
            Assert.Contains(await subscriptions.ReadDigestAsync(owner, default), entry => entry.SubscriptionId == first.Id);
        }
        finally
        {
            await worker.StopAsync(default);
        }

        async Task RefreshAsync(string run)
        {
            var job = await orchestrator.QueueAsync(owner, Request(run));
            await WaitAsync(orchestrator, owner, job.Id, item => item.IsTerminal);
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
    public async Task ConditionalRefreshBackfillsArticlesAndRetainsFullTextOnlyForTheNewestOwnerEntries()
    {
        await using var database = await postgres.CreateAppMigratedAsync();
        var factory = database.CreateContextFactory();
        var owner = await CreateOwnerAsync(factory, "reader");
        var other = await CreateOwnerAsync(factory, "other");
        var subscription = await SeedAsync(factory, owner, "reader");
        var otherSubscription = await SeedAsync(factory, other, "other", paused: true);
        var contexts = new OwnerScopedDbContextFactory(factory);
        var now = DateTimeOffset.UtcNow;
        const string articleText = "The coastal survey tracked changes in nesting grounds for a third year. Volunteers collected observations from every site in the program.";
        const string articleLink = "https://article.example/story";
        var feedUrl = "https://reader.example/feed?synthetic=only";

        await using var db = contexts.CreateDbContext(owner);
        var feed = await db.NewsSubscriptions.SingleAsync();
        feed.ValidatorUrl = feedUrl;
        feed.DocumentHash = "previous-feed";
        feed.ETag = "\"v1\"";
        db.NewsEntries.AddRange(Enumerable.Range(0, NewsRefreshJobHandler.RetainedArticlesPerOwner)
            .Select(index => StoredEntry(owner, subscription, $"old-{index}", now.AddMinutes(-index - 1))));
        db.NewsEntries.Add(new NewsEntry
        {
            OwnerId = owner, SubscriptionId = subscription, Key = "pending", ContentHash = "existing",
            Title = "Pending article", FeedTitle = "Reader feed", FirstSeenAtUtc = now,
            Url = articleLink, Excerpt = "Feed teaser"
        });
        await db.SaveChangesAsync();
        await using var otherDb = contexts.CreateDbContext(other);
        otherDb.NewsEntries.Add(StoredEntry(other, otherSubscription, "other", now.AddYears(-1)));
        await otherDb.SaveChangesAsync();

        var articleRequests = 0;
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
            Assert.Equal("\"v1\"", Assert.Single(request.Headers.IfNoneMatch).Tag);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotModified));
        });
        await using var services = JobServices(factory, fetcher).BuildServiceProvider();
        var orchestrator = services.GetRequiredService<IAgentOrchestratorService>();
        var worker = services.GetRequiredService<JobWorker>();
        await worker.StartAsync(default);
        try
        {
            var job = await orchestrator.QueueAsync(owner, Request("backfill"));
            Assert.Equal(WorkItemStatus.Completed, (await WaitAsync(orchestrator, owner, job.Id, item => item.IsTerminal)).Status);
            Assert.Equal(1, articleRequests);
            var pending = await db.NewsEntries.AsNoTracking().SingleAsync(entry => entry.Key == "pending");
            Assert.Equal(ArticleAvailability.FullArticle, pending.ArticleStatus);
            Assert.Equal(articleText, pending.ReadArticle().SummaryInput(pending.Excerpt));
            Assert.Equal("Publisher title", pending.ArticleTitle);
            Assert.Equal(NewsRefreshJobHandler.RetainedArticlesPerOwner,
                await db.NewsEntries.CountAsync(entry => entry.ArticleText != null));
            Assert.Null(await db.NewsEntries.Where(entry => entry.Key == $"old-{NewsRefreshJobHandler.RetainedArticlesPerOwner - 1}")
                .Select(entry => entry.ArticleText).SingleAsync());
            Assert.Equal("Previously fetched text", await otherDb.NewsEntries.Select(entry => entry.ArticleText).SingleAsync());
            var digest = await new NewsSubscriptions(new NewsSubscriptionStore(contexts, TimeProvider.System), fetcher, new NewsOpmlListStore(contexts, TimeProvider.System)).ReadDigestAsync(owner, default);
            Assert.Equal("Full article", digest[0].StatusLabel);
            Assert.Equal("Feed teaser", digest[0].Excerpt);
        }
        finally
        {
            await worker.StopAsync(default);
        }
    }

    private static NewsEntry StoredEntry(Guid owner, Guid subscription, string key, DateTimeOffset firstSeen) => new()
    {
        OwnerId = owner, SubscriptionId = subscription, Key = key, ContentHash = "existing",
        Title = "Stored entry", FeedTitle = "Fixture", FirstSeenAtUtc = firstSeen,
        ArticleStatus = ArticleAvailability.FullArticle, ArticleText = "Previously fetched text"
    };

    [PostgresFact]
    public async Task ReplayAndConditionalRefreshKeepStableEntriesPerSubscription()
    {
        await using var database = await postgres.CreateAppMigratedAsync();
        var factory = database.CreateContextFactory();
        var owner = await CreateOwnerAsync(factory, "reader");
        var alpha = await SeedAsync(factory, owner, "alpha");
        await SeedAsync(factory, owner, "beta");
        var calls = 0;
        using var fetcher = NewsFeedTests.FakeFetcher((req, _) =>
        {
            calls++;
            var response = Rss("Original", "Excerpt");
            if (calls > 2)
            {
                Assert.Equal("\"v1\"", Assert.Single(req.Headers.IfNoneMatch).Tag);
                Assert.Equal(Modified, req.Headers.IfModifiedSince);
                if (req.RequestUri!.Host == "alpha.example")
                {
                    response.Dispose();
                    response = calls <= 4 ? new HttpResponseMessage(HttpStatusCode.NotModified) : Rss("Revised", "Changed");
                }
            }
            return Task.FromResult(response);
        });
        await using var services = JobServices(factory, fetcher).BuildServiceProvider();
        var orchestrator = services.GetRequiredService<IAgentOrchestratorService>();
        var queue = services.GetRequiredService<PostgresJobQueue>();
        var work = await orchestrator.QueueAsync(owner, Request("initial"));
        Assert.Equal(work.Id, (await orchestrator.QueueAsync(owner, Request("initial"))).Id);

        var firstAttempt = Assert.IsType<JobSnapshot>(await queue.ClaimAsync(default));
        await using (var scope = services.CreateAsyncScope())
        {
            var handler = scope.ServiceProvider.GetRequiredService<IJobHandler<NewsRefreshPayload>>();
            await handler.RunAsync(JsonSerializer.Deserialize<NewsRefreshPayload>(firstAttempt.Payload)!,
                new JobExecution(firstAttempt, queue), default);
        }

        await using var db = new OwnerScopedDbContextFactory(factory).CreateDbContext(owner);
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
            var replayed = await WaitAsync(orchestrator, owner, work.Id, item => item.IsTerminal);
            Assert.Equal(WorkItemStatus.Completed, replayed.Status);
            Assert.Equal(2, replayed.SuccessfulSteps);
            Assert.Equal(2, calls);
            Assert.Equal(2, await db.Jobs.Where(job => job.Id == firstAttempt.Id).Select(job => job.Attempts).SingleAsync());

            var unchanged = await orchestrator.QueueAsync(owner, Request("unchanged"));
            unchanged = await WaitAsync(orchestrator, owner, unchanged.Id, item => item.IsTerminal);
            Assert.Equal("No new or updated news.", unchanged.Message);
            Assert.Equal(4, calls); // Alpha returned 304; Beta sent the same bytes again.
            Assert.Equal(originalAlpha.ContentHash, await db.NewsEntries.Where(entry => entry.SubscriptionId == alpha)
                .Select(entry => entry.ContentHash).SingleAsync());

            var changed = await orchestrator.QueueAsync(owner, Request("changed"));
            changed = await WaitAsync(orchestrator, owner, changed.Id, item => item.IsTerminal);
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

    [PostgresFact]
    public async Task SchedulerCoalescesActiveWorkAndRetriesOnlyFailingSourcesWithBackoff()
    {
        await using var database = await postgres.CreateAppMigratedAsync();
        var factory = database.CreateContextFactory();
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
            "healthy.example" => Rss($"Healthy {++healthyCalls}", "Saved"),
            "flaky.example" => ++errorCalls < 3 ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : Rss("Recovered", "Saved"),
            _ => throw new InvalidOperationException("Paused and other-owner feeds must not be fetched.")
        }));
        await using var services = JobServices(factory, fetcher, TimeSpan.FromMinutes(1)).BuildServiceProvider();
        var orchestrator = services.GetRequiredService<IAgentOrchestratorService>();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var scheduler = new NewsRefreshScheduler(services.GetRequiredService<PostgresJobQueue>(), orchestrator, Options.Create(new NewsRefreshOptions()), clock,
            NullLogger<NewsRefreshScheduler>.Instance);
        await Task.WhenAll(scheduler.EnqueueDueAsync(default), scheduler.EnqueueDueAsync(default));
        var work = Assert.Single(await orchestrator.GetAllAsync(owner));
        Assert.True(work.CanCancel);
        Assert.True(work.ReplaySafe);
        Assert.Empty(await orchestrator.GetAllAsync(other));
        Assert.Equal(work.Id, (await orchestrator.QueueAsync(owner, Request("manual-while-queued"))).Id);

        await using var db = new OwnerScopedDbContextFactory(factory).CreateDbContext(owner);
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
                var failed = await WaitAsync(orchestrator, owner, work.Id,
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
                Assert.Single(await orchestrator.GetAllAsync(owner));
                await db.Jobs.ExecuteUpdateAsync(setters => setters.SetProperty(job => job.AvailableAt, DateTimeOffset.UtcNow));
            }

            var completed = await WaitAsync(orchestrator, owner, work.Id, item => item.IsTerminal);
            Assert.Equal(WorkItemStatus.Completed, completed.Status);
            Assert.Equal((2, 0), (completed.SuccessfulSteps, completed.FailedSteps));
            Assert.Equal(1, healthyCalls);
            Assert.Equal(3, errorCalls);
            Assert.Null(await db.NewsSubscriptions.Where(feed => feed.Id == flaky).Select(feed => feed.RefreshError).SingleAsync());
            Assert.Equal(2, await db.NewsEntries.CountAsync());
            await using var otherDb = new OwnerScopedDbContextFactory(factory).CreateDbContext(other);
            Assert.Empty(await otherDb.NewsEntries.ToListAsync());
        }
        finally
        {
            await worker.StopAsync(default);
        }
    }

    [PostgresFact]
    public async Task NewsKeepsSavedDigestDuringRefreshAndFailureAndWorkstreamsCanCancel()
    {
        await using var database = await postgres.CreateAppMigratedAsync();
        var factory = database.CreateContextFactory();
        var owner = await CreateOwnerAsync(factory, "reader");
        var subscriptionId = await SeedAsync(factory, owner, "publisher");
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var fetcher = NewsFeedTests.FakeFetcher(async (_, ct) =>
        {
            switch (Interlocked.Increment(ref calls))
            {
                case 1: return Rss("Saved headline", "Saved excerpt");
                case 2:
                    blocked.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                    return Rss("Must not be saved", "Cancelled");
                default: return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        });
        await using var services = JobServices(factory, fetcher).BuildServiceProvider();
        var orchestrator = services.GetRequiredService<IAgentOrchestratorService>();
        var initial = await orchestrator.QueueAsync(owner, Request("initial"));
        var worker = services.GetRequiredService<JobWorker>();
        await worker.StartAsync(default);
        try
        {
            await WaitAsync(orchestrator, owner, initial.Id, item => item.Status == WorkItemStatus.Completed);
            var subscriptions = new NewsSubscriptions(new NewsSubscriptionStore(new OwnerScopedDbContextFactory(factory), TimeProvider.System), fetcher,
            new NewsOpmlListStore(new OwnerScopedDbContextFactory(factory), TimeProvider.System));
            var savedAt = Assert.Single(await subscriptions.ListAsync(owner)).LastSuccessfulRefreshAtUtc;
            Assert.NotNull(savedAt);
            await using var context = new BunitContext();
            context.Services.AddSharedPaneInputs().AddNewsPaneInputs();
            context.Services.AddSingleton(new OwnerScopedDbContextFactory(factory));
            context.Services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
            context.Services.AddSingleton(orchestrator);
            context.Services.AddSingleton<INewsSubscriptionStore>(subscriptions);
            context.AddAuthorization().SetAuthorized("reader").SetClaims(new Claim(OwnerIdentity.ClaimType, owner.ToString()));

            var pane = new PaneViewContext(await orchestrator.GetAllAsync(owner), null, default, default);
            var news = context.Render<NewsTab>(parameters => parameters.Add(p => p.Context, pane));
            news.WaitForAssertion(() => Assert.Contains("Saved headline", news.Markup));
            var refresh = news.FindAll("button").Single(button => button.TextContent == "Refresh feeds");
            refresh.Click();
            await blocked.Task.WaitAsync(TimeSpan.FromSeconds(10));

            var activeJobs = await orchestrator.GetAllAsync(owner);
            var active = Assert.Single(activeJobs, item => item.Status == WorkItemStatus.Running);
            Assert.True(active.CanCancel, $"Expected active refresh {active.Id} to be cancellable: {active.Message}");
            var activePane = pane with
            {
                WorkItems = activeJobs,
                Cancel = Microsoft.AspNetCore.Components.EventCallback.Factory.Create<WorkItemProgress>(
                    this, async item => { await orchestrator.CancelAsync(owner, item.Id); })
            };
            news.Render(parameters => parameters.Add(p => p.Context, activePane));
            Assert.Contains("Saved headline", news.Markup);
            Assert.Contains("Refresh running", news.Markup);

            var tasks = context.Render<TasksTab>(parameters => parameters.Add(p => p.Context, activePane));
            await tasks.FindAll(".job-row")
                .Single(row => row.QuerySelector(".status-chip")!.TextContent == "Running")
                .ClickAsync(new());
            tasks.WaitForAssertion(() =>
                Assert.Contains(tasks.FindAll(".pane-detail__actions button"), button => button.TextContent == "Cancel"));
            await tasks.FindAll(".pane-detail__actions button")
                .Single(button => button.TextContent == "Cancel")
                .ClickAsync(new());
            await WaitAsync(orchestrator, owner, active.Id, item => item.Status == WorkItemStatus.Cancelled);
            var saved = Assert.Single(await subscriptions.ReadDigestAsync(owner, default));
            Assert.Equal("Saved headline", saved.Title);

            var failed = await orchestrator.QueueAsync(owner, Request("fails"));
            await WaitAsync(orchestrator, owner, failed.Id, item => item.Status == WorkItemStatus.Failed);
            var failedPane = pane with { WorkItems = await orchestrator.GetAllAsync(owner) };
            news.Render(parameters => parameters.Add(p => p.Context, failedPane));
            Assert.Contains("Saved headline", news.Markup);
            news.FindAll(".pane-rail-item").Single(item => item.TextContent.Contains("Subscriptions")).Click();
            news.Find(".feed-row").Click();
            news.WaitForAssertion(() => Assert.Contains("Last refresh failed: The feed server returned HTTP 404.", news.Markup));
            Assert.DoesNotContain("No new or updated news", news.Markup);
            Assert.Equal(savedAt, Assert.Single(await subscriptions.ListAsync(owner)).LastSuccessfulRefreshAtUtc);
            Assert.True(await subscriptions.RemoveAsync(owner, subscriptionId));
            Assert.Equal(saved.Key, Assert.Single(await subscriptions.ReadDigestAsync(owner, default)).Key);
        }
        finally
        {
            await worker.StopAsync(default);
        }
    }

    [PostgresFact]
    public async Task CoalescedRequestAndRetryReplaysReturnTheAcknowledgedJob()
    {
        await using var database = await postgres.CreateAppMigratedAsync();
        var factory = database.CreateContextFactory();
        var owner = await CreateOwnerAsync(factory, "reader");
        var other = await CreateOwnerAsync(factory, "other");
        await SeedAsync(factory, owner, "alpha");
        using var fetcher = NewsFeedTests.FakeFetcher(_ => throw new InvalidOperationException("No fetches in this test."));
        await using var services = JobServices(factory, fetcher).BuildServiceProvider();
        var orchestrator = services.GetRequiredService<IAgentOrchestratorService>();
        await using var db = new OwnerScopedDbContextFactory(factory).CreateDbContext(owner);

        Task Finish(string id, WorkItemStatus status) => db.Jobs.Where(job => job.Id == Guid.Parse(id))
            .ExecuteUpdateAsync(setters => setters.SetProperty(job => job.Status, status));

        var failed = await orchestrator.QueueAsync(owner, Request("failed"));
        await Finish(failed.Id, WorkItemStatus.Failed);
        var active = await orchestrator.QueueAsync(owner, Request("a"));
        Assert.Equal(active.Id, (await orchestrator.QueueAsync(owner, Request("b"))).Id);
        Assert.Equal(active.Id, (await orchestrator.RetryAsync(owner, failed.Id))?.Id);
        // Another owner's identical request key is independent.
        Assert.NotEqual(active.Id, (await orchestrator.QueueAsync(other, Request("b"))).Id);

        await Finish(active.Id, WorkItemStatus.Completed);
        Assert.Equal(active.Id, (await orchestrator.QueueAsync(owner, Request("b"))).Id);
        Assert.Equal(active.Id, (await orchestrator.RetryAsync(owner, failed.Id))?.Id);
        Assert.Equal(2, await db.Jobs.CountAsync());

        var fresh = await orchestrator.QueueAsync(owner, Request("c"));
        Assert.NotEqual(active.Id, fresh.Id);
        Assert.Equal(3, await db.Jobs.CountAsync());
    }

    internal static void AddQueueServices(IServiceCollection services, IDbContextFactory<TayOsDbContext> factory)
    {
        services.AddLogging();
        services.AddSingleton(factory);
        services.AddSingleton<OwnerScopedDbContextFactory>();
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddSingleton(new ProtectedCache(new EphemeralDataProtectionProvider()));
        services.AddSingleton<JobSignals>();
        services.AddSingleton<PostgresJobQueue>();
        services.AddSingleton<IJobQueue>(provider => provider.GetRequiredService<PostgresJobQueue>());
        services.AddSingleton<IAgentOrchestratorService, PostgresAgentOrchestrator>();
        services.AddSingleton(JobHandlerRegistration.For<NewsRefreshPayload>(JobKind.RefreshNews, replaySafe: true));
        services.AddOptions<JobRunnerOptions>();
    }

    private static IServiceCollection JobServices(IDbContextFactory<TayOsDbContext> factory, PublicHttpFetcher fetcher, TimeSpan? delay = null)
    {
        var services = new ServiceCollection();
        AddQueueServices(services, factory);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<INewsRefreshStore, NewsRefreshStore>();
        services.AddSingleton<NewsCredentialStore>();
        services.AddSingleton<INewsFetchCredentials>(provider => provider.GetRequiredService<NewsCredentialStore>());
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

    private static Task<Guid> CreateOwnerAsync(IDbContextFactory<TayOsDbContext> factory, string name) =>
        new AppUserStore(factory, TimeProvider.System).ResolveAsync("https://login.example.test", name, null, default);

    private static async Task<Guid> SeedAsync(IDbContextFactory<TayOsDbContext> factory, Guid owner, string name, bool paused = false)
    {
        await using var db = new OwnerScopedDbContextFactory(factory).CreateDbContext(owner);
        var feed = new NewsSubscription { OwnerId = owner, Title = name, FeedUrl = $"https://{name}.example/feed?synthetic=only", IsPaused = paused };
        db.NewsSubscriptions.Add(feed);
        await db.SaveChangesAsync();
        return feed.Id;
    }

    private static TabWorkRequest Request(string id) =>
        new(id, "news", "Refresh news feeds", Kind: JobKind.RefreshNews);

    private static async Task<WorkItemProgress> WaitAsync(IAgentOrchestratorService orchestrator, Guid owner, string id,
        Func<WorkItemProgress, bool> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        WorkItemProgress? latest = null;
        while (!timeout.IsCancellationRequested)
        {
            latest = await orchestrator.GetByIdAsync(owner, id);
            if (latest is not null && predicate(latest))
            {
                return latest;
            }
            await Task.Delay(40);
        }
        throw new TimeoutException($"News job did not reach the expected state: {latest?.Status}: {latest?.Message}");
    }

    private static readonly DateTimeOffset Modified = new(2026, 12, 16, 8, 0, 0, TimeSpan.Zero);

    private static HttpResponseMessage Rss(string title, string excerpt) => new(HttpStatusCode.OK)
    {
        Content = new StringContent($"""
            <rss version="2.0"><channel><title>Synthetic</title><link>https://publisher.example/</link><description>Fixture</description>
              <item><guid>same-id</guid><title>{title}</title><description>{excerpt}</description></item>
            </channel></rss>
            """) { Headers = { LastModified = Modified } },
        Headers = { ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"v1\"") }
    };
}
