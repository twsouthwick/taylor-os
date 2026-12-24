using Microsoft.AspNetCore.Http.Features;
using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Components.Panes.News;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Services.News;
using TayOs.Tests.Infrastructure;
using Xunit;
using static TayOs.Tests.NewsRefreshTests;

namespace TayOs.Tests;

[Collection(AppHostCollection.Name)]
public sealed class NewsOpmlRefreshTests(PostgresFixture postgres)
{
    [PostgresFact]
    public async Task FollowedOpmlListKeepsItsFeedsInSyncWithoutTouchingDirectFeeds()
    {
        const string listUrl = "https://lists.example/reading.opml";
        const string direct = "https://direct.example/feed";
        await using var database = await postgres.CreateNewsMigratedAsync();
        var factory = database.CreateNewsContextFactory();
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
            return Task.FromResult(RssResponse(uri.Host, "Excerpt"));
        });
        await using var services = JobServices(factory, fetcher).BuildServiceProvider();
        using var previewServices = TestFeedSources.Services();
        var contexts = new OwnerContexts(factory);
        var feedState = services.GetServices<IDbFeedStateCleanup>().ToArray();
        NewsSubscriptions subscriptions(Guid owner) => new(new NewsSubscriptionStore(contexts.For(owner), feedState: feedState),
            TestFeedSources.Binder(owner, fetcher, previewServices),
            new NewsOpmlListStore(contexts.For(owner), TimeProvider.System, services.GetRequiredService<IOwnerChangePublisher>(),
                feedState: feedState),
            TestUsers.User(owner));
        Assert.True(await subscriptions(owner).AddAsync(direct));
        Assert.True(await subscriptions(owner).FollowOpmlAsync(listUrl));
        Assert.False(await subscriptions(owner).FollowOpmlAsync(listUrl));
        Assert.Empty(await subscriptions(other).ListOpmlAsync());
        var list = Assert.Single(await subscriptions(owner).ListOpmlAsync());
        Assert.Equal("Reading list", list.Title);

        await using var ownerScope = await services.GetRequiredService<IServiceScopeFactory>()
            .CreateUserScopeAsync(new TestCurrentUser(owner).User);
        var orchestrator = ownerScope.ServiceProvider.GetRequiredService<IAgentOrchestratorService>();
        var worker = services.GetRequiredService<JobWorker>();
        await worker.StartAsync(default);
        try
        {
            await RefreshAsync("first");
            var feeds = await subscriptions(owner).ListAsync();
            Assert.Null(Assert.Single(feeds, feed => feed.FeedUrl == direct).OpmlListId);
            var first = Assert.Single(feeds, feed => feed.FeedUrl == "https://first.example/feed");
            Assert.Equal((list.Id, "Reading list"), (first.OpmlListId, first.Group));
            Assert.NotNull(first.LastSuccessfulRefreshAtUtc);
            Assert.False(await subscriptions(owner).RemoveAsync(first.Id));
            Assert.Equal(NewsEditResult.Updated,
                await subscriptions(owner).EditAsync(first.Id, first.Version, "My first feed", "Mine", false));

            listEtag = "\"v2\"";
            await RefreshAsync("unchanged-content-new-etag");
            await using (var db = contexts.CreateDbContext(owner))
            {
                Assert.Equal(listEtag, Assert.Single(await ReadRssStatesAsync(db), row => row.OpmlListId == list.Id).ETag);
            }
            sendNotModified = true;
            await RefreshAsync("not-modified-list");
            sendNotModified = false;
            var edited = Assert.Single(await subscriptions(owner).ListAsync(), feed => feed.Id == first.Id);
            Assert.Equal(("My first feed", "Mine"), (edited.Title, edited.Group));

            listed = ["https://first.example/feed", direct];
            await RefreshAsync("canonical-redirect");
            var canonical = Assert.Single(await subscriptions(owner).ListAsync(), feed => feed.Id == first.Id);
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
            feeds = await subscriptions(owner).ListAsync();
            Assert.Contains(feeds, feed => feed.Id == first.Id);
            Assert.Contains(feeds, feed => feed.FeedUrl == direct);
            Assert.DoesNotContain(feeds, feed => feed.FeedUrl == "https://second.example/feed");
            Assert.NotNull(Assert.Single(await subscriptions(owner).ListOpmlAsync()).SyncError);
            await using (var db = contexts.CreateDbContext(owner))
            {
                Assert.DoesNotContain(await ReadRssStatesAsync(db), row => row.OpmlListId == list.Id);
            }

            failSecondFeed = false;
            await RefreshAsync("changed");
            feeds = await subscriptions(owner).ListAsync();
            Assert.Equal([direct, "https://second.example/feed"], feeds.Select(feed => feed.FeedUrl).Order());
            Assert.Contains(await subscriptions(owner).ReadDigestAsync(default), entry => entry.SubscriptionId == first.Id);

            listIsValid = false;
            await RefreshAsync("broken");
            Assert.Equal(2, (await subscriptions(owner).ListAsync()).Count);
            Assert.NotNull(Assert.Single(await subscriptions(owner).ListOpmlAsync()).SyncError);

            await ownerScope.ServiceProvider.GetRequiredService<ITayOsUserRefresh>().RefreshAsync(default);
            var source = Assert.IsAssignableFrom<IFeedSource>(ownerScope.ServiceProvider.GetRequiredService<ITayOsUser>().Feed(list.Id));
            Assert.NotNull(source.Features.Get<IFeedListFeature>());
            Assert.Null(source.Features.Get<IFeedEntriesFeature>());
            Assert.True(await subscriptions(owner).UnfollowOpmlAsync(list.Id));
            Assert.True(source.ChangeToken.HasChanged);
            Assert.Equal(direct, Assert.Single(await subscriptions(owner).ListAsync()).FeedUrl);
            Assert.Contains(await subscriptions(owner).ReadDigestAsync(default), entry => entry.SubscriptionId == first.Id);
            await using (var db = contexts.CreateDbContext(owner))
            {
                var state = Assert.Single(await ReadRssStatesAsync(db));
                Assert.Null(state.OpmlListId);
                Assert.Equal(direct, state.ValidatorUrl);
            }
        }
        finally
        {
            await worker.StopAsync(default);
        }

        async Task RefreshAsync(string run)
        {
            var job = await orchestrator.QueueAsync(Request(run));
            await WaitAsync(orchestrator, job.Id, item => item.IsTerminal);
        }
    }
}
