using System.Net;
using System.Text.Json;
using Microsoft.Extensions.FileProviders;
using NSubstitute;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Services.News;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class NewsOpmlSyncTests
{
    private const string ListUrl = "https://lists.example/reading.opml";
    private const string Rss = """
        <rss version="2.0"><channel><title>Listed feed</title><link>https://publisher.example/</link><description>Fixture</description></channel></rss>
        """;

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    [InlineData(HttpStatusCode.PartialContent, false)]
    [InlineData(HttpStatusCode.OK, false)]
    public async Task AFailedOrPartialReadRecordsTheErrorAndChangesNoFeeds(HttpStatusCode status, bool transient)
    {
        var test = new Harness();
        using var fetcher = NewsFeedTests.FakeFetcher(_ => new HttpResponseMessage(status)
        {
            Content = new StringContent(status == HttpStatusCode.OK ? "<html>not an outline</html>" : "<opml><body/></opml>")
        });

        var (feeds, error, isTransient) = await test.SyncAsync(fetcher);

        Assert.Empty(feeds);
        Assert.NotNull(error);
        Assert.Equal(transient, isTransient);
        await test.Store.Received(1).FailAsync(test.Execution.Job.Lease, test.ListId, error, Arg.Any<CancellationToken>());
        await test.Store.DidNotReceiveWithAnyArgs().SaveAsync(default, default, null!, default);
    }

    [Fact]
    public async Task OnlyNewEntriesAreCheckedAndFailuresNeverDropListedFeeds()
    {
        var test = new Harness(state => state with
        {
            EntryUrls = new HashSet<string> { "https://member.example/feed" },
            FollowedUrls = new HashSet<string> { "https://direct.example/feed" }
        });
        var requested = new List<string>();
        using var fetcher = NewsFeedTests.FakeFetcher(uri =>
        {
            lock (requested)
            {
                requested.Add(uri.AbsoluteUri);
            }
            return uri.AbsoluteUri switch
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
                _ => Ok(Rss)
            };
        });
        NewsOpmlSyncResult? saved = null;
        test.Store.SaveAsync(test.Execution.Job.Lease, test.ListId, Arg.Do<NewsOpmlSyncResult>(result => saved = result),
            Arg.Any<CancellationToken>()).Returns([test.ListId]);

        var (feeds, error, _) = await test.SyncAsync(fetcher);

        Assert.Null(error);
        Assert.Equal([test.ListId], feeds);
        Assert.DoesNotContain("https://member.example/feed", requested);
        Assert.DoesNotContain("https://direct.example/feed", requested);
        Assert.DoesNotContain(requested, url => url.Contains("query.example", StringComparison.Ordinal));
        Assert.NotNull(saved);
        Assert.Equal("Morning reads", saved.Title);
        Assert.Equal(1, saved.Pending);
        Assert.Equal(["https://direct.example/feed", "https://down.example/feed", "https://member.example/feed",
            "https://new.example/feed", "https://old.example/feed", "https://page.example/feed"], saved.EntryUrls.Order());
        Assert.Equal([("https://new.example/feed", "https://new.example/feed", "Tech"),
            ("https://old.example/feed", "https://moved.example/feed", "Morning reads")],
            saved.Additions.Select(addition => (addition.EntryUrl, addition.Feed.Url, addition.Group)).Order());
    }

    [Fact]
    public async Task AProviderDisabledDuringReconciliationDoesNotCompleteTheList()
    {
        const string feedUrl = "https://new.example/feed";
        var test = new Harness();
        var user = test.Execution.User;
        var choices = Substitute.For<IUserProviders>();
        var enabled = true;
        var disableAfterList = true;
        var feedReads = 0;
        choices.IsEnabledAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(_ => enabled);
        user.Features.Set(choices);
        user.Features.Set<IUserData>(Substitute.For<IUserData>());
        using var fetcher = NewsFeedTests.FakeFetcher(uri =>
        {
            if (uri.AbsoluteUri == ListUrl)
            {
                enabled = !disableAfterList;
                return Ok($"""<opml version="2.0"><body><outline xmlUrl="{feedUrl}"/></body></opml>""");
            }
            Interlocked.Increment(ref feedReads);
            return Ok(Rss);
        });
        using var services = TestFeedSources.Services();
        var binder = new FeedSourceBinder(user, fetcher, services);
        var execution = await test.ExecutionAsync(binder);
        var sync = new NewsOpmlSync(test.Store, binder);

        var disabled = await Assert.ThrowsAsync<ProviderDisabledException>(() => sync.SyncAsync(test.ListId, execution, default));

        Assert.Equal(0, feedReads);
        await test.Store.Received(1).FailAsync(test.Job.Lease, test.ListId, disabled.Message, Arg.Any<CancellationToken>());
        await test.Store.DidNotReceiveWithAnyArgs().SaveAsync(default, default, null!, default);

        enabled = true;
        disableAfterList = false;
        await sync.SyncAsync(test.ListId, execution, default);

        Assert.Equal(1, feedReads);
        await test.Store.Received(1).SaveAsync(test.Job.Lease, test.ListId,
            Arg.Is<NewsOpmlSyncResult>(result => result.Reconcile && result.Pending == 0
                && result.Additions.Single().Feed.Url == feedUrl), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UnfollowingDuringReconciliationStopsSubsequentRequests()
    {
        const string feedUrl = "https://new.example/feed";
        var test = new Harness();
        var active = true;
        var requests = new List<string>();
        test.Store.IsActiveAsync(test.ListId, Arg.Any<CancellationToken>()).Returns(_ => active);
        using var fetcher = NewsFeedTests.FakeFetcher(uri =>
        {
            requests.Add(uri.AbsoluteUri);
            if (uri.AbsoluteUri == ListUrl)
                return Ok($"""<opml version="2.0"><body><outline xmlUrl="{feedUrl}"/></body></opml>""");
            active = false;
            return new HttpResponseMessage(HttpStatusCode.MovedPermanently)
            {
                Headers = { Location = new Uri("https://moved.example/feed") }
            };
        });

        var (feeds, _, _) = await test.SyncAsync(fetcher);

        Assert.Empty(feeds);
        Assert.Equal([ListUrl, feedUrl], requests);
        await test.Store.Received(1).SaveAsync(test.Job.Lease, test.ListId,
            Arg.Is<NewsOpmlSyncResult>(result => result.Additions.Count == 0), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AnUnchangedListPassesItsPendingUpdateWithoutReconciling()
    {
        var test = new Harness();
        var update = Substitute.For<IFeedStateUpdate>();
        var feature = Substitute.For<IFeedListFeature>();
        feature.ReadAsync(Arg.Any<CancellationToken>()).Returns(new FeedRead<OpmlEntry, string>(new(ListUrl), null, null, update));
        var source = Substitute.For<IFeedSource>();
        var features = new Microsoft.AspNetCore.Http.Features.FeatureCollection();
        features.Set(feature);
        source.Features.Returns(features);
        source.Id.Returns(test.ListId);
        var execution = TestUsers.Execution(test.Job, test.Queue, user: TestUsers.Features(test.Job.OwnerId, feeds: [source]));

        await new NewsOpmlSync(test.Store, null!).SyncAsync(test.ListId, execution, default);

        await test.Store.Received(1).SaveAsync(test.Execution.Job.Lease, test.ListId,
            NewsOpmlSyncResult.Unchanged(update),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RefreshReadsListsFirstAndRefreshesTheFeedsTheyFollow()
    {
        var test = new Harness();
        var listed = Guid.NewGuid();
        test.Store.SaveAsync(test.Execution.Job.Lease, test.ListId, Arg.Any<NewsOpmlSyncResult>(), Arg.Any<CancellationToken>())
            .Returns([listed]);
        var refresh = Substitute.For<INewsRefreshStore>();
        using var fetcher = NewsFeedTests.FakeFetcher(uri => uri.AbsoluteUri == ListUrl
            ? Ok("""<opml version="2.0"><body><outline xmlUrl="https://new.example/feed"/></body></opml>""")
            : Ok(Rss));
        using var services = TestFeedSources.Services();
        var binder = TestFeedSources.Binder(test.Job.OwnerId, fetcher, services);
        var execution = await test.ExecutionAsync(binder);
        var feedRefresh = Substitute.For<IUserFeedRefresh>();
        execution.User.Features.Set(feedRefresh);
        var handler = new NewsRefresh(refresh, Substitute.For<IArticleReader>(),
            Substitute.For<Microsoft.Extensions.Logging.ILogger<NewsRefreshJobHandler>>(), Substitute.For<INewsFetchCredentials>(),
            new NewsFetchCancellation(), Substitute.For<ITransientFailureDetector>(),
            new NewsOpmlSync(test.Store, binder));

        await handler.RunAsync(new NewsRefreshPayload([], [test.ListId]), execution, default);
        var incomplete = JsonSerializer.Deserialize<NewsRefreshPayload>($$"""{"SubscriptionIds":["{{listed}}"]}""")!;
        await Assert.ThrowsAsync<JobFailedException>(() => handler.RunAsync(incomplete, execution, default));

        // The list is read through the user's refreshed feed entries, so feeds it just followed are bound.
        await feedRefresh.Received(1).RefreshAsync(Arg.Any<CancellationToken>());
        await refresh.Received(1).ReadAsync(listed, Arg.Any<CancellationToken>());
        await test.Store.Received(1).ReadForSyncAsync(test.ListId, Arg.Any<CancellationToken>());
    }

    private static HttpResponseMessage Ok(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    private sealed class Harness
    {
        public INewsOpmlSyncStore Store { get; } = Substitute.For<INewsOpmlSyncStore>();
        public Guid ListId { get; } = Guid.NewGuid();
        public JobSnapshot Job { get; } = new()
        {
            OwnerId = Guid.NewGuid(), Id = Guid.NewGuid(), ExecutionId = Guid.NewGuid(), LeaseToken = Guid.NewGuid(), Kind = NewsJobKinds.RefreshNews
        };
        public JobContext Execution { get; }
        public IJobLeaseStore Queue { get; } = Substitute.For<IJobLeaseStore>();

        public Harness(Func<NewsOpmlSyncState, NewsOpmlSyncState>? configure = null)
        {
            Queue.CheckpointAsync(Job, Arg.Any<int>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<JobResult>(), default).Returns(true);
            Execution = TestUsers.Execution(Job, Queue);
            var state = new NewsOpmlSyncState(new HashSet<string>(), new HashSet<string>(), new HashSet<string>());
            Store.ReadForSyncAsync(ListId, Arg.Any<CancellationToken>()).Returns(configure?.Invoke(state) ?? state);
            Store.IsActiveAsync(ListId, Arg.Any<CancellationToken>()).Returns(true);
        }

        /// <summary>The job's context for a user who follows the list, bound without stored provider state.</summary>
        public async Task<JobContext> ExecutionAsync(FeedSourceBinder binder)
        {
            var list = await binder.BindAsync(FeedSourceKind.Opml, new Uri(ListUrl), Guid.Empty, "Reading list",
                NullChangeToken.Singleton, default);
            return TestUsers.Execution(Job, Queue, user: TestUsers.Features(Job.OwnerId, feeds: [TestFeedSources.As(ListId, list)]));
        }

        public async Task<(Guid[] Feeds, string? Error, bool ErrorIsTransient)> SyncAsync(PublicHttpFetcher fetcher)
        {
            using var services = TestFeedSources.Services();
            var binder = TestFeedSources.Binder(Job.OwnerId, fetcher, services);
            return await new NewsOpmlSync(Store, binder).SyncAsync(ListId, await ExecutionAsync(binder), default);
        }
    }
}
