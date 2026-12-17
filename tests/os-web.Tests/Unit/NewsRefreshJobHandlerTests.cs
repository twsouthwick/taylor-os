using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Services.News;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class NewsRefreshJobHandlerTests
{
    private static readonly NewsRefreshState Feed = new("https://news.example.test/feed", null, null, null, null,
        null, null, 0, null, false);

    [Fact]
    public async Task OnlyAnOwnedActiveFeedIsFetchedAndSavedWithTheExecutionAndLease()
    {
        var test = new Harness();
        var missing = Guid.NewGuid();
        test.Store.ReadAsync(test.Job.OwnerId, missing, default).Returns((NewsRefreshState?)null);
        var requests = new List<Uri>();
        using var fetcher = NewsFeedTests.FakeFetcher(url =>
        {
            requests.Add(url);
            return Rss();
        });
        test.Save().Returns(new NewsRefreshOutcome(1, null, false));

        var outcome = await test.RunAsync(fetcher, missing, test.FeedId);

        Assert.Equal(Feed.FeedUrl, Assert.Single(requests).AbsoluteUri);
        Assert.Equal(1, outcome.Result.SuccessfulSteps);
        Assert.Equal("1 new or updated news entry.", outcome.Message);
        await test.Store.Received(1).ReadAsync(test.Job.OwnerId, missing, default);
        await test.Store.Received(1).ReadCandidatesAsync(test.Job.OwnerId, test.FeedId,
            Arg.Is<IReadOnlyCollection<FeedItem>?>(items => items != null && items.Count == 1), default);
        await test.Store.ReceivedWithAnyArgs(1).SaveAsync(default, default, default, null, null, null, null, null, false, default);
        await test.Store.Received(1).SaveAsync(test.Execution.Lease, test.Job.ExecutionId, test.FeedId,
            Arg.Is<FeedValidators?>(validators => validators != null && validators.Url == Feed.FeedUrl),
            Arg.Is<string?>(hash => hash != null), Arg.Is<IReadOnlyCollection<FeedItem>?>(items => items != null && items.Count == 1),
            Arg.Any<IReadOnlyDictionary<string, SourceArticle>?>(), Arg.Is<string?>(error => error == null), false, default);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    [InlineData(HttpStatusCode.NotFound, false)]
    public async Task FeedErrorsAreCheckpointedAndOnlyTemporaryErrorsRetry(HttpStatusCode status, bool transient)
    {
        var test = new Harness();
        using var fetcher = NewsFeedTests.FakeFetcher(_ => new HttpResponseMessage(status));
        var error = $"The feed server returned HTTP {(int)status}.";
        test.Save().Returns(new NewsRefreshOutcome(0, error, transient));

        if (transient)
        {
            var retry = await Assert.ThrowsAsync<TransientJobException>(() => test.RunAsync(fetcher, test.FeedId));
            Assert.Equal("news_unavailable", retry.ErrorCode);
        }
        else
        {
            var outcome = await test.RunAsync(fetcher, test.FeedId);
            Assert.Equal(1, outcome.Result.FailedSteps);
        }

        await test.Store.Received(1).SaveAsync(test.Execution.Lease, test.Job.ExecutionId, test.FeedId,
            null, null, null, null, error, transient, default);
        await test.Queue.Received(1).CheckpointAsync(test.Job, 1, 90, Arg.Any<string>(),
            Arg.Is<JobResult>(result => result.FailedSteps == 1 && result.SuccessfulSteps == 0), default);
    }

    [Fact]
    public async Task SavesTheReaderOutcomeForTheOwnedCandidateWithoutFetchingArticleHtml()
    {
        var test = new Harness();
        var candidate = new ArticleCandidate("sample", "https://article.example.test/story", "Feed excerpt");
        var article = new SourceArticle(ArticleAvailability.FeedExcerptOnly, "Temporarily unavailable", null, Retryable: true);
        test.Store.ReadCandidatesAsync(test.Job.OwnerId, test.FeedId, Arg.Any<IReadOnlyCollection<FeedItem>?>(), default)
            .Returns(new[] { candidate });
        test.Reader.ReadAsync(candidate.Url, candidate.Excerpt, Arg.Any<CancellationToken>()).Returns(article);
        test.Save().Returns(new NewsRefreshOutcome(1, null, false));
        using var fetcher = NewsFeedTests.FakeFetcher(url =>
        {
            Assert.Equal(Feed.FeedUrl, url.AbsoluteUri);
            return Rss();
        });

        await test.RunAsync(fetcher, test.FeedId);

        await test.Store.Received(1).SaveAsync(test.Execution.Lease, test.Job.ExecutionId, test.FeedId,
            Arg.Any<FeedValidators?>(), Arg.Any<string?>(), Arg.Any<IReadOnlyCollection<FeedItem>?>(),
            Arg.Is<IReadOnlyDictionary<string, SourceArticle>?>(articles => articles != null && articles.Count == 1
                && articles.ContainsKey(candidate.Key) && articles[candidate.Key] == article),
            Arg.Is<string?>(error => error == null), false, default);
    }

    [Fact]
    public async Task ReplayUsesCommittedSuccessAndRefetchesOnlyTheTransientFailure()
    {
        var test = new Harness();
        var completed = Guid.NewGuid();
        test.Store.ReadAsync(test.Job.OwnerId, completed, default).Returns(Feed with
        {
            FeedUrl = "https://news.example.test/committed", LastRefreshExecutionId = test.Job.ExecutionId, LastRefreshChangedEntries = 1
        });
        test.Store.ReadAsync(test.Job.OwnerId, test.FeedId, default).Returns(Feed with
        {
            LastRefreshExecutionId = test.Job.ExecutionId, LastRefreshJobId = test.Job.Id,
            RefreshError = "Temporary failure.", RefreshErrorIsTransient = true
        });
        test.Save().Returns(new NewsRefreshOutcome(1, null, false));
        var requests = new List<Uri>();
        using var fetcher = NewsFeedTests.FakeFetcher(url =>
        {
            requests.Add(url);
            return Rss();
        });

        var outcome = await test.RunAsync(fetcher, completed, test.FeedId);

        Assert.Equal(2, outcome.Result.SuccessfulSteps);
        Assert.Equal("2 new or updated news entries.", outcome.Message);
        Assert.Equal(Feed.FeedUrl, Assert.Single(requests).AbsoluteUri);
    }

    [Fact]
    public async Task LeaseLossAtSaveStopsWithoutCheckpointing()
    {
        var test = new Harness();
        using var fetcher = NewsFeedTests.FakeFetcher(_ => Rss());
        test.Save().ThrowsAsync(new OperationCanceledException("Synthetic lease loss."));

        await Assert.ThrowsAsync<OperationCanceledException>(() => test.RunAsync(fetcher, test.FeedId));

        await test.Queue.DidNotReceiveWithAnyArgs().CheckpointAsync(default!, default, default, default!, default!, default);
    }

    [Fact]
    public async Task ATemporaryStoreFailureRetriesWithoutCheckpointing()
    {
        var test = new Harness();
        using var fetcher = NewsFeedTests.FakeFetcher(_ => Rss());
        test.Save().ThrowsAsync(new NpgsqlException("Synthetic database outage.", new IOException()));

        var error = await Assert.ThrowsAsync<TransientJobException>(() => test.RunAsync(fetcher, test.FeedId));

        Assert.Equal("database_unavailable", error.ErrorCode);
        await test.Queue.DidNotReceiveWithAnyArgs().CheckpointAsync(default!, default, default, default!, default!, default);
    }

    private static HttpResponseMessage Rss() => new(HttpStatusCode.OK)
    {
        Content = new StringContent("""
            <rss version="2.0"><channel><title>Synthetic feed</title><link>https://news.example.test/</link>
            <description>Sample</description><item><guid>sample</guid><title>Example</title><description>Excerpt</description></item>
            </channel></rss>
            """)
    };

    private sealed class Harness
    {
        public INewsRefreshStore Store { get; } = Substitute.For<INewsRefreshStore>();
        public IArticleReader Reader { get; } = Substitute.For<IArticleReader>();
        public IJobQueue Queue { get; } = Substitute.For<IJobQueue>();
        public Guid FeedId { get; } = Guid.NewGuid();
        public JobSnapshot Job { get; } = new()
        {
            OwnerId = Guid.NewGuid(), Id = Guid.NewGuid(), ExecutionId = Guid.NewGuid(), LeaseToken = Guid.NewGuid(), Kind = JobKind.RefreshNews
        };
        public JobExecution Execution { get; }

        public Harness()
        {
            Execution = new(Job, Queue);
            Store.ReadAsync(Job.OwnerId, FeedId, default).Returns(Feed);
            Store.ReadCandidatesAsync(Job.OwnerId, FeedId, Arg.Any<IReadOnlyCollection<FeedItem>?>(), default)
                .Returns(Array.Empty<ArticleCandidate>());
            Queue.CheckpointAsync(Job, Arg.Any<int>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<JobResult>(), default).Returns(true);
        }

        public Task<NewsRefreshOutcome?> Save() => Store.SaveAsync(Execution.Lease, Job.ExecutionId, FeedId,
            Arg.Any<FeedValidators?>(), Arg.Any<string?>(), Arg.Any<IReadOnlyCollection<FeedItem>?>(),
            Arg.Any<IReadOnlyDictionary<string, SourceArticle>?>(), Arg.Any<string?>(), Arg.Any<bool>(), default);

        public Task<JobOutcome> RunAsync(PublicHttpFetcher fetcher, params Guid[] feeds) =>
            new NewsRefreshJobHandler(Store, fetcher, Reader, NullLogger<NewsRefreshJobHandler>.Instance)
                .RunAsync(new(feeds), Execution, default);
    }
}
