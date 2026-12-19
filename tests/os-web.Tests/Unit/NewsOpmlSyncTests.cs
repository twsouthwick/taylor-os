using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using NSubstitute;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Services.News;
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
        await test.Store.Received(1).FailAsync(test.Execution.Lease, test.ListId, error, Arg.Any<CancellationToken>());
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
        test.Store.SaveAsync(test.Execution.Lease, test.ListId, Arg.Do<NewsOpmlSyncResult>(result => saved = result),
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
    public async Task AnUnchangedListIsNotReadAgain()
    {
        var test = new Harness(state => state with
        {
            ValidatorUrl = ListUrl, ETag = "\"v1\"", DocumentHash = "previous"
        });
        using var fetcher = NewsFeedTests.FakeFetcher((request, _) =>
        {
            Assert.Equal("\"v1\"", Assert.Single(request.Headers.IfNoneMatch).Tag);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotModified));
        });

        await test.SyncAsync(fetcher);

        await test.Store.Received(1).SaveAsync(test.Execution.Lease, test.ListId,
            NewsOpmlSyncResult.Unchanged(new FeedValidators(ListUrl, "\"v1\"", null)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task IdenticalDocumentWithANewValidatorKeepsTheNewValidator()
    {
        const string body = "<opml version=\"2.0\"><body/></opml>";
        var hash = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(body)));
        var test = new Harness(state => state with { DocumentHash = hash, ValidatorUrl = ListUrl, ETag = "\"v1\"" });
        using var fetcher = NewsFeedTests.FakeFetcher((request, _) =>
        {
            Assert.Equal("\"v1\"", Assert.Single(request.Headers.IfNoneMatch).Tag);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body),
                Headers = { ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"v2\"") }
            });
        });

        await test.SyncAsync(fetcher);

        await test.Store.Received(1).SaveAsync(test.Execution.Lease, test.ListId,
            NewsOpmlSyncResult.Unchanged(new FeedValidators(ListUrl, "\"v2\"", null)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RefreshReadsListsFirstAndRefreshesTheFeedsTheyFollow()
    {
        var test = new Harness();
        var listed = Guid.NewGuid();
        test.Store.SaveAsync(test.Execution.Lease, test.ListId, Arg.Any<NewsOpmlSyncResult>(), Arg.Any<CancellationToken>())
            .Returns([listed]);
        var refresh = Substitute.For<INewsRefreshStore>();
        using var fetcher = NewsFeedTests.FakeFetcher(uri => uri.AbsoluteUri == ListUrl
            ? Ok("""<opml version="2.0"><body><outline xmlUrl="https://new.example/feed"/></body></opml>""")
            : Ok(Rss));
        var handler = new NewsRefreshJobHandler(refresh, fetcher, Substitute.For<IArticleReader>(),
            Substitute.For<Microsoft.Extensions.Logging.ILogger<NewsRefreshJobHandler>>(), Substitute.For<INewsFetchCredentials>(),
            new NewsFetchCancellation(), NewsRefreshJobHandlerTests.Catalog(), Substitute.For<INewsPublisherSessions>(),
            new NewsOpmlSync(test.Store, fetcher));

        await handler.RunAsync(new NewsRefreshPayload([], [test.ListId]), test.Execution, default);
        // Jobs queued before lists existed have no list IDs and still refresh their feeds.
        var legacy = JsonSerializer.Deserialize<NewsRefreshPayload>($$"""{"SubscriptionIds":["{{listed}}"]}""")!;
        await handler.RunAsync(legacy, test.Execution, default);

        await refresh.Received(2).ReadAsync(test.Job.OwnerId, listed, Arg.Any<CancellationToken>());
        await test.Store.Received(1).ReadForSyncAsync(test.Job.OwnerId, test.ListId, Arg.Any<CancellationToken>());
    }

    private static HttpResponseMessage Ok(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    private sealed class Harness
    {
        public INewsOpmlSyncStore Store { get; } = Substitute.For<INewsOpmlSyncStore>();
        public Guid ListId { get; } = Guid.NewGuid();
        public JobSnapshot Job { get; } = new()
        {
            OwnerId = Guid.NewGuid(), Id = Guid.NewGuid(), ExecutionId = Guid.NewGuid(), LeaseToken = Guid.NewGuid(), Kind = JobKind.RefreshNews
        };
        public JobExecution Execution { get; }

        public Harness(Func<NewsOpmlSyncState, NewsOpmlSyncState>? configure = null)
        {
            var queue = Substitute.For<IJobLeaseStore>();
            queue.CheckpointAsync(Job, Arg.Any<int>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<JobResult>(), default).Returns(true);
            Execution = new(Job, queue);
            var state = new NewsOpmlSyncState(ListUrl, "Reading list", null, null, null, null,
                new HashSet<string>(), new HashSet<string>(), new HashSet<string>());
            Store.ReadForSyncAsync(Job.OwnerId, ListId, Arg.Any<CancellationToken>()).Returns(configure?.Invoke(state) ?? state);
        }

        public Task<(Guid[] Feeds, string? Error, bool ErrorIsTransient)> SyncAsync(PublicHttpFetcher fetcher) =>
            new NewsOpmlSync(Store, fetcher).SyncAsync(ListId, Execution, default);
    }
}
