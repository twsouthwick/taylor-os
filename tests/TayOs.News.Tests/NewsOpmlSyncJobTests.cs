using System.Net;
using System.Net.Http.Headers;
using NSubstitute;
using TayOs.Services;
using TayOs.Services.News;
using TayOs.Testing.Fakes;
using Xunit;

namespace TayOs.News.Tests;

/// <summary>Followed OPML lists, read by News's refresh job through the RSS provider.</summary>
[Trait("Category", "Unit")]
public sealed class NewsOpmlSyncJobTests
{
    private const string ListUrl = "https://lists.example/reading.opml";

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    [InlineData(HttpStatusCode.PartialContent, false)]
    [InlineData(HttpStatusCode.OK, false)]
    public async Task AFailedOrPartialListReadRecordsItsErrorAndKeepsTheListsFeeds(HttpStatusCode status, bool transient)
    {
        // Arrange
        await using var test = new NewsSourceTestHost(request => request.RequestUri!.AbsoluteUri == ListUrl
            ? new HttpResponseMessage(status)
            {
                Content = new StringContent(status == HttpStatusCode.OK ? "<html>not an outline</html>" : "<opml><body/></opml>")
            }
            : NewsSourceTestHost.Rss());
        Guid list = default, member = default;
        var (user, stores) = await test.OpenAsync(owner =>
        {
            list = owner.Lists.Seed(ListUrl, "Reading list");
            member = owner.Feeds.Seed("https://member.example/feed", "Member", "Reading list", opmlListId: list);
        });

        // Act
        var failure = await Record.ExceptionAsync(() => test.RefreshAsync(new NewsSourceTestHost.Attempt(user), [], [list]));

        // Assert
        Assert.Equal(transient, failure is TransientJobException);
        Assert.NotNull(Assert.Single(await user.News.Subscriptions.ListOpmlAsync()).SyncError);
        Assert.Equal([member], (await user.News.Subscriptions.ListAsync()).Select(feed => feed.Id));
        Assert.Empty(stores.Lists.Syncs);
        Assert.Empty(stores.Refresh.Saves);
    }

    [Fact]
    public async Task OnlyNewEntriesAreCheckedAndFailuresNeverDropListedFeeds()
    {
        // Arrange
        await using var test = new NewsSourceTestHost(request => request.RequestUri!.AbsoluteUri switch
        {
            ListUrl => Ok("""
                <opml version="2.0"><head><title>Morning reads</title></head><body>
                    <outline text="Tech"><outline xmlUrl="https://new.example/feed"/></outline>
                    <outline xmlUrl="https://member.example/feed"/>
                    <outline xmlUrl="https://direct.example/feed"/>
                    <outline xmlUrl="https://down.example/feed"/>
                    <outline xmlUrl="https://page.example/feed"/>
                    <outline xmlUrl="https://old.example/feed"/>
                    <outline xmlUrl="https://query.example/feed?token=secret"/>
                </body></opml>
                """),
            "https://down.example/feed" => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            "https://page.example/feed" => Ok("<html><body>Not a feed</body></html>"),
            "https://old.example/feed" => new HttpResponseMessage(HttpStatusCode.MovedPermanently)
            {
                Headers = { Location = new Uri("https://moved.example/feed") }
            },
            _ => NewsSourceTestHost.Rss()
        });
        Guid list = default;
        var (user, stores) = await test.OpenAsync(owner =>
        {
            list = owner.Lists.Seed(ListUrl, "Reading list");
            owner.Feeds.Seed("https://member.example/feed", "Member", "Reading list", opmlListId: list);
            owner.Feeds.Seed("https://direct.example/feed", "Direct");
        });

        // Act
        await test.RefreshAsync(new NewsSourceTestHost.Attempt(user), [], [list]);

        // Assert
        var requested = Requested(test);
        // The listed member is read once, by the feed refresh that follows the list; it isn't validated again.
        Assert.Single(requested, url => url == "https://member.example/feed");
        Assert.DoesNotContain("https://direct.example/feed", requested);
        Assert.DoesNotContain(requested, url => url.Contains("query.example", StringComparison.Ordinal));
        var saved = Assert.Single(stores.Lists.Syncs).Result;
        Assert.Equal("Morning reads", saved.Title);
        Assert.Equal(1, saved.Pending);
        Assert.Equal(["https://direct.example/feed", "https://down.example/feed", "https://member.example/feed",
            "https://new.example/feed", "https://old.example/feed", "https://page.example/feed"], saved.EntryUrls.Order());
        Assert.Equal([("https://new.example/feed", "https://new.example/feed", "Tech"),
            ("https://old.example/feed", "https://moved.example/feed", "Morning reads")],
            saved.Additions.Select(addition => (addition.EntryUrl, addition.Feed.Url, addition.Group)).Order());
        Assert.Equal(["https://direct.example/feed", "https://member.example/feed", "https://moved.example/feed",
            "https://new.example/feed"], (await user.News.Subscriptions.ListAsync()).Select(feed => feed.FeedUrl).Order());
        Assert.Equal("One listed feed couldn't be checked. It will be retried on the next refresh.",
            Assert.Single(await user.News.Subscriptions.ListOpmlAsync()).SyncError);
    }

    [Fact]
    public async Task AProviderDisabledDuringReconciliationDoesNotCompleteTheList()
    {
        // Arrange
        const string feedUrl = "https://new.example/feed";
        var enabled = true;
        var feedReads = 0;
        await using var test = new NewsSourceTestHost(request =>
        {
            if (request.RequestUri!.AbsoluteUri == ListUrl)
            {
                enabled = false;
                return Ok($"""<opml version="2.0"><body><outline xmlUrl="{feedUrl}"/></body></opml>""");
            }
            Interlocked.Increment(ref feedReads);
            return NewsSourceTestHost.Rss();
        });
        test.Providers.IsEnabledAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(_ => enabled);
        Guid list = default;
        var (user, stores) = await test.OpenAsync(owner => list = owner.Lists.Seed(ListUrl, "Reading list"));

        // Act
        var disabled = await Assert.ThrowsAsync<ProviderDisabledException>(
            () => test.RefreshAsync(new NewsSourceTestHost.Attempt(user), [], [list]));

        // Assert
        Assert.Equal(0, feedReads);
        Assert.Equal(disabled.Message, Assert.Single(await user.News.Subscriptions.ListOpmlAsync()).SyncError);
        Assert.Empty(stores.Lists.Syncs);
        Assert.Empty(await user.News.Subscriptions.ListAsync());
    }

    [Fact]
    public async Task AListReadAfterItsProviderIsReenabledFollowsItsFeeds()
    {
        // Arrange
        const string feedUrl = "https://new.example/feed";
        await using var test = new NewsSourceTestHost(request => request.RequestUri!.AbsoluteUri == ListUrl
            ? Ok($"""<opml version="2.0"><body><outline xmlUrl="{feedUrl}"/></body></opml>""")
            : NewsSourceTestHost.Rss());
        var enabled = false;
        test.Providers.IsEnabledAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(_ => enabled);
        Guid list = default;
        var (user, stores) = await test.OpenAsync(owner => list = owner.Lists.Seed(ListUrl, "Reading list"));
        await Assert.ThrowsAsync<ProviderDisabledException>(() => test.RefreshAsync(new NewsSourceTestHost.Attempt(user), [], [list]));
        enabled = true;

        // Act
        await test.RefreshAsync(new NewsSourceTestHost.Attempt(user), [], [list]);

        // Assert
        var saved = Assert.Single(stores.Lists.Syncs).Result;
        Assert.True(saved.Reconcile);
        Assert.Equal(0, saved.Pending);
        Assert.Equal(feedUrl, Assert.Single(saved.Additions).Feed.Url);
        Assert.Null(Assert.Single(await user.News.Subscriptions.ListOpmlAsync()).SyncError);
        Assert.Equal(feedUrl, Assert.Single(await user.News.Subscriptions.ListAsync()).FeedUrl);
    }

    [Fact]
    public async Task UnfollowingDuringReconciliationStopsSubsequentRequests()
    {
        // Arrange
        const string feedUrl = "https://new.example/feed";
        Guid list = default;
        TayOsTestHost.OpenedUser? reader = null;
        await using var test = new NewsSourceTestHost(request =>
        {
            if (request.RequestUri!.AbsoluteUri == ListUrl)
                return Ok($"""<opml version="2.0"><body><outline xmlUrl="{feedUrl}"/></body></opml>""");
            Assert.True(reader!.News.Subscriptions.UnfollowOpmlAsync(list).GetAwaiter().GetResult());
            return new HttpResponseMessage(HttpStatusCode.MovedPermanently)
            {
                Headers = { Location = new Uri("https://moved.example/feed") }
            };
        });
        var (user, stores) = await test.OpenAsync(owner => list = owner.Lists.Seed(ListUrl, "Reading list"));
        reader = user;

        // Act
        await test.RefreshAsync(new NewsSourceTestHost.Attempt(user), [], [list]);

        // Assert
        Assert.Equal([ListUrl, feedUrl], Requested(test));
        Assert.Empty(Assert.Single(stores.Lists.Syncs).Result.Additions);
        Assert.Empty(await user.News.Subscriptions.ListAsync());
        Assert.Empty(await user.News.Subscriptions.ListOpmlAsync());
    }

    [Fact]
    public async Task AnUnchangedListIsReadConditionallyAndSavesOnlyItsProviderState()
    {
        // Arrange
        await using var test = new NewsSourceTestHost(request =>
        {
            if (request.RequestUri!.AbsoluteUri != ListUrl)
                return NewsSourceTestHost.Rss();
            if (request.Headers.IfNoneMatch.SingleOrDefault()?.Tag == "\"v1\"")
                return new HttpResponseMessage(HttpStatusCode.NotModified);
            var response = Ok("""<opml version="2.0"><body><outline xmlUrl="https://new.example/feed"/></body></opml>""");
            response.Headers.ETag = new EntityTagHeaderValue("\"v1\"");
            return response;
        });
        Guid list = default;
        var (user, stores) = await test.OpenAsync(owner => list = owner.Lists.Seed(ListUrl, "Reading list"));
        await test.RefreshAsync(new NewsSourceTestHost.Attempt(user), [], [list]);
        var followed = Assert.Single(await user.News.Subscriptions.ListAsync());
        await user.News.Subscriptions.EditAsync(followed.Id, followed.Version, "My feed", "Mine", false);

        // Act
        await test.RefreshAsync(new NewsSourceTestHost.Attempt(user), [], [list]);

        // Assert
        var conditional = test.Http.Requests.Last(request => request.RequestUri!.AbsoluteUri == ListUrl);
        Assert.Equal("\"v1\"", Assert.Single(conditional.Headers.IfNoneMatch).Tag);
        var unchanged = stores.Lists.Syncs[^1].Result;
        Assert.NotNull(unchanged.StateUpdate);
        Assert.Equal(NewsOpmlSyncResult.Unchanged(unchanged.StateUpdate), unchanged);
        var kept = Assert.Single(await user.News.Subscriptions.ListAsync());
        Assert.Equal((followed.Id, "My feed", "Mine"), (kept.Id, kept.Title, kept.Group));
    }

    [Fact]
    public async Task AListedUrlThatNowRedirectsToItsFeedKeepsTheFeedAndItsEdits()
    {
        // Arrange
        await using var test = new NewsSourceTestHost(request => request.RequestUri!.AbsoluteUri switch
        {
            ListUrl => Ok("""<opml version="2.0"><body><outline xmlUrl="https://first.example/feed"/></body></opml>"""),
            _ => NewsSourceTestHost.Rss()
        });
        Guid list = default, first = default;
        var (user, stores) = await test.OpenAsync(owner =>
        {
            list = owner.Lists.Seed(ListUrl, "Reading list");
            first = owner.Feeds.Seed("https://first.example/feed", "My first feed", "Mine", opmlListId: list,
                opmlEntryUrl: "https://alias.example/feed");
        });

        // Act
        await test.RefreshAsync(new NewsSourceTestHost.Attempt(user), [], [list]);

        // Assert
        var feed = Assert.Single(await user.News.Subscriptions.ListAsync());
        Assert.Equal((first, "My first feed", "Mine", "https://first.example/feed"),
            (feed.Id, feed.Title, feed.Group, feed.FeedUrl));
        Assert.Equal("https://first.example/feed", stores.Feeds.OpmlEntryUrl(first));
    }

    [Fact]
    public async Task AListWithAnUncheckedFeedKeepsItsFeedsAndIsReadInFullNextTime()
    {
        // Arrange
        await using var test = new NewsSourceTestHost(request => request.RequestUri!.AbsoluteUri switch
        {
            ListUrl => ListWithEtag("https://second.example/feed"),
            "https://second.example/feed" => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            _ => NewsSourceTestHost.Rss()
        });
        Guid list = default, first = default;
        var (user, _) = await test.OpenAsync(owner =>
        {
            list = owner.Lists.Seed(ListUrl, "Reading list");
            first = owner.Feeds.Seed("https://first.example/feed", "First", "Reading list", opmlListId: list);
        });
        await test.RefreshAsync(new NewsSourceTestHost.Attempt(user), [], [list]);

        // Act
        await test.RefreshAsync(new NewsSourceTestHost.Attempt(user), [], [list]);

        // Assert
        var reads = test.Http.Requests.Where(request => request.RequestUri!.AbsoluteUri == ListUrl).ToArray();
        Assert.Equal(2, reads.Length);
        Assert.All(reads, read => Assert.Empty(read.Headers.IfNoneMatch));
        Assert.Equal([first], (await user.News.Subscriptions.ListAsync()).Select(feed => feed.Id));
        Assert.NotNull(Assert.Single(await user.News.Subscriptions.ListOpmlAsync()).SyncError);
    }

    [Fact]
    public async Task AChangedListReplacesTheFeedsItNoLongerNames()
    {
        // Arrange
        await using var test = new NewsSourceTestHost(request => request.RequestUri!.AbsoluteUri == ListUrl
            ? ListWithEtag("https://second.example/feed")
            : NewsSourceTestHost.Rss());
        Guid list = default, direct = default;
        var (user, _) = await test.OpenAsync(owner =>
        {
            list = owner.Lists.Seed(ListUrl, "Reading list");
            owner.Feeds.Seed("https://first.example/feed", "First", "Reading list", opmlListId: list);
            direct = owner.Feeds.Seed("https://direct.example/feed", "Direct");
        });

        // Act
        await test.RefreshAsync(new NewsSourceTestHost.Attempt(user), [], [list]);

        // Assert
        var feeds = await user.News.Subscriptions.ListAsync();
        Assert.Equal(["https://direct.example/feed", "https://second.example/feed"], feeds.Select(feed => feed.FeedUrl).Order());
        Assert.Null(Assert.Single(feeds, feed => feed.Id == direct).OpmlListId);
        Assert.Equal((list, "Reading list"), feeds.Where(feed => feed.Id != direct).Select(feed => (feed.OpmlListId, feed.Group)).Single());
    }

    [Fact]
    public async Task RefreshReadsListsFirstAndRefreshesTheFeedsTheyFollow()
    {
        // Arrange
        await using var test = new NewsSourceTestHost(request => request.RequestUri!.AbsoluteUri == ListUrl
            ? Ok("""<opml version="2.0"><body><outline xmlUrl="https://new.example/feed"/></body></opml>""")
            : NewsSourceTestHost.Rss());
        Guid list = default;
        var (user, stores) = await test.OpenAsync(owner => list = owner.Lists.Seed(ListUrl, "Reading list"));

        // Act
        await test.RefreshAsync(new NewsSourceTestHost.Attempt(user), [], [list]);

        // Assert
        var listed = Assert.Single(await user.News.Subscriptions.ListAsync());
        Assert.Equal(listed.Id, Assert.Single(stores.Refresh.Saves).Id);
        Assert.Equal(ListUrl, Requested(test)[0]);
    }

    [Fact]
    public async Task ARefreshWithoutItsListIdsFailsWithoutRetrying()
    {
        // Arrange
        await using var test = new NewsSourceTestHost();
        Guid feed = default;
        var (user, stores) = await test.OpenAsync(owner => feed = owner.Feeds.Seed(NewsSourceTestHost.FeedUrl, "Feed"));

        // Act
        var failure = await Assert.ThrowsAsync<JobFailedException>(() => test.RefreshAsync(new NewsSourceTestHost.Attempt(user),
            $$"""{"SubscriptionIds":["{{feed}}"]}"""));

        // Assert
        Assert.Equal("invalid_payload", failure.ErrorCode);
        Assert.Empty(stores.Refresh.Saves);
        Assert.Empty(test.Http.Requests);
    }

    private static HttpResponseMessage Ok(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    private static HttpResponseMessage ListWithEtag(string feedUrl)
    {
        var response = Ok($"""<opml version="2.0"><head><title>Reading list</title></head><body><outline xmlUrl="{feedUrl}"/></body></opml>""");
        response.Headers.ETag = new EntityTagHeaderValue("\"v1\"");
        return response;
    }

    private static string[] Requested(NewsSourceTestHost test) => [.. test.Http.Requests
        .Where(request => request.RequestUri!.AbsolutePath != "/robots.txt")
        .Select(request => request.RequestUri!.AbsoluteUri)];
}
