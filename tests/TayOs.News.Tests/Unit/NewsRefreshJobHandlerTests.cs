using System.Net;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Services.News;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class NewsRefreshJobHandlerTests
{
    private const string FeedUrl = "https://news.example.test/feed";
    private static readonly NewsRefreshState Feed = new(null, null, 0, null, false);

    [Theory]
    [InlineData("fixture&amp;grant", "https://publisher.example/", "", "", "")]
    [InlineData("Synthetic", "https://publisher.example/?key=fixture&amp;grant", "", "", "")]
    [InlineData("Synthetic", "https://publisher.example/", "fixture&amp;grant", "", "")]
    [InlineData("Synthetic", "https://publisher.example/", "Example", "<link>https://external.example/?key=fixture&amp;grant</link>", "")]
    [InlineData("Synthetic", "https://publisher.example/", "Example", "<link>https://external.example/?key=fixture%26grant</link>", "")]
    [InlineData("Synthetic", "https://publisher.example/", "Example", "", "Read fixture&amp;amp;grant")]
    public async Task EscapedFeedCredentialIsRejectedBeforeDigestOrArticleFetch(string channelTitle, string site,
        string itemTitle, string itemLink, string excerpt)
    {
        const string origin = "https://news.example.test";
        const string password = "fixture&grant";
        var test = new Harness();
        var revision = Guid.NewGuid();
        test.SetFeed(test.FeedId, Feed with
        {
            CredentialRevision = revision,
            FeedAccess = new(test.FeedId, NewsCredentialUse.Feed, origin, NewsCredentialStatus.Connected, false)
        });
        test.Credentials.ReadForFetchAsync(test.FeedId, revision, NewsCredentialUse.Feed, origin,
            Arg.Any<CancellationToken>()).Returns(new NewsCredentialInput(NewsCredentialScheme.Basic, "fixture", password));
        test.Credentials.IsCurrentAsync(test.FeedId, revision, NewsCredentialUse.Feed, origin,
            Arg.Any<CancellationToken>()).Returns(true);
        test.Save().Returns(new NewsRefreshOutcome(0, NewsRequestCredential.ReflectedResponse, false));
        using var fetcher = NewsFeedTests.FakeFetcher(uri =>
        {
            Assert.Equal(FeedUrl, uri.AbsoluteUri);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"""
                    <rss version="2.0"><channel><title>{channelTitle}</title><link>{site}</link><description>Sample</description>
                    <item><guid>sample</guid><title>{itemTitle}</title>{itemLink}<description>{excerpt}</description></item>
                    </channel></rss>
                    """)
            };
        });

        var outcome = await test.RunAsync(fetcher, test.FeedId);

        Assert.Equal(1, outcome.Result.FailedSteps);
        Assert.DoesNotContain(password, outcome.ToString());
        Assert.Empty(test.Reader.ReceivedCalls());
        await test.Store.DidNotReceiveWithAnyArgs().ReadCandidatesAsync(default, null, default!, default);
        await test.Store.Received(1).SaveAsync(test.Execution.Job.Lease, test.Job.ExecutionId, test.FeedId,
            null, null, null, NewsRequestCredential.ReflectedResponse, false,
            Arg.Any<CancellationToken>(), new NewsRefreshAccess(revision, false, origin, null));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.OK)]
    public async Task ProtectedFeedFailureStopsRetriesAndDoesNotReportCredentials(HttpStatusCode status)
    {
        const string origin = "https://news.example.test";
        const string token = "synthetic-expired-grant";
        var test = new Harness();
        var revision = Guid.NewGuid();
        var state = Feed with
        {
            CredentialRevision = revision,
            FeedAccess = new(test.FeedId, NewsCredentialUse.Feed, origin, NewsCredentialStatus.Connected, false)
        };
        test.SetFeed(test.FeedId, state);
        test.Credentials.ReadForFetchAsync(test.FeedId, revision, NewsCredentialUse.Feed, origin,
            Arg.Any<CancellationToken>()).Returns(new NewsCredentialInput(NewsCredentialScheme.Bearer, null, token));
        test.Credentials.IsCurrentAsync(test.FeedId, revision, NewsCredentialUse.Feed, origin,
            Arg.Any<CancellationToken>()).Returns(true);
        test.Save().Returns(new NewsRefreshOutcome(0, NewsCredentialStore.SignInReason, false));
        var requests = 0;
        using var fetcher = NewsFeedTests.FakeFetcher((request, _) =>
        {
            requests++;
            Assert.Equal(token, request.Headers.Authorization?.Parameter);
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(status == HttpStatusCode.OK
                    ? "<html><title>Sign in</title><form><input type=password></form></html>"
                    : token)
            });
        });

        var outcome = await test.RunAsync(fetcher, test.FeedId);

        Assert.Equal(1, outcome.Result.FailedSteps);
        Assert.DoesNotContain(token, outcome.ToString());
        Assert.DoesNotContain(test.Logger.ReceivedCalls().SelectMany(call => call.GetArguments()),
            argument => argument?.ToString()?.Contains(token, StringComparison.Ordinal) == true);
        await test.Store.Received(1).SaveAsync(test.Execution.Job.Lease, test.Job.ExecutionId, test.FeedId,
            null, null, null, NewsCredentialStore.SignInReason, false,
            Arg.Any<CancellationToken>(), new NewsRefreshAccess(revision, true, origin, null));
        test.SetFeed(test.FeedId, state with { FeedSignInRequired = true });
        await test.RunAsync(fetcher, test.FeedId);
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task AFeedReconnectedAfterItsEntryWasBoundIsSavedAgainstTheBoundRevision()
    {
        const string origin = "https://news.example.test";
        var stale = Guid.NewGuid();
        var current = Guid.NewGuid();
        var connected = Feed with { FeedAccess = new(Guid.Empty, NewsCredentialUse.Feed, origin, NewsCredentialStatus.Connected, false) };
        // The entry was bound before the reconnect, when the old credential could no longer be read.
        var test = new Harness { BoundAs = connected with { CredentialRevision = stale } };
        test.SetFeed(test.FeedId, connected with { CredentialRevision = current });
        using var fetcher = NewsFeedTests.FakeFetcher(_ => throw new InvalidOperationException("Nothing is fetched."));

        await test.RunAsync(fetcher, test.FeedId);

        // The store rejects the stale revision, so the newly connected credential isn't expired.
        await test.Store.Received(1).SaveAsync(test.Execution.Job.Lease, test.Job.ExecutionId, test.FeedId,
            null, null, null, NewsCredentialStore.SignInReason, false,
            Arg.Any<CancellationToken>(), new NewsRefreshAccess(stale, true, origin, null));
        await test.Store.DidNotReceive().SaveAsync(Arg.Any<JobLease>(), Arg.Any<Guid>(), Arg.Any<Guid>(),
            Arg.Any<IFeedStateUpdate?>(), Arg.Any<IReadOnlyCollection<FeedItem>?>(),
            Arg.Any<IReadOnlyDictionary<string, SourceArticle>?>(), Arg.Any<string?>(), Arg.Any<bool>(),
            Arg.Any<CancellationToken>(), Arg.Is<NewsRefreshAccess?>(access => access != null && access.Revision == current));
    }

    [Fact]
    public async Task AReadableCredentialIsNotExpiredWhenNoProviderCanReadTheFeed()
    {
        const string origin = "https://news.example.test";
        var test = new Harness { WithoutFeedProvider = true };
        var revision = Guid.NewGuid();
        test.SetFeed(test.FeedId, Feed with
        {
            CredentialRevision = revision,
            FeedAccess = new(test.FeedId, NewsCredentialUse.Feed, origin, NewsCredentialStatus.Connected, false)
        });
        test.Credentials.ReadForFetchAsync(test.FeedId, revision, NewsCredentialUse.Feed, origin,
            Arg.Any<CancellationToken>()).Returns(new NewsCredentialInput(NewsCredentialScheme.Bearer, null, "synthetic-token"));
        test.Save().Returns(new NewsRefreshOutcome(0, "Feed sources can't be read.", false));
        using var fetcher = NewsFeedTests.FakeFetcher(_ => throw new InvalidOperationException("No provider should fetch."));

        await test.RunAsync(fetcher, test.FeedId);

        await test.Store.Received(1).SaveAsync(test.Execution.Job.Lease, test.Job.ExecutionId, test.FeedId,
            null, null, null, Arg.Is<string?>(error => error != NewsCredentialStore.SignInReason), false,
            Arg.Any<CancellationToken>(), Arg.Is<NewsRefreshAccess?>(access => access == null || !access.FeedSignInRequired));
    }

    [Fact]
    public async Task RevokingActiveAccessCancelsTheHttpReadAndDiscardsItsResult()
    {
        var test = new Harness();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var fetcher = NewsFeedTests.FakeFetcher(async (_, ct) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, new FakeTimeProvider(), ct);
            return Rss();
        });
        var job = test.RunAsync(fetcher, test.FeedId);
        await started.Task;
        test.Cancellation.Cancel(test.Job.OwnerId, test.FeedId);
        await job;

        await test.Store.DidNotReceiveWithAnyArgs().SaveAsync(default, default, default, null, null, null, null, false, default);
    }

    [Fact]
    public async Task AFeedPausedDuringResolutionIsSkippedWithoutRecordingASignInFailure()
    {
        var test = new Harness { IsPausedDuringResolution = true };
        var requests = 0;
        using var fetcher = NewsFeedTests.FakeFetcher(_ =>
        {
            requests++;
            return Rss();
        });

        var paused = await test.RunAsync(fetcher, test.FeedId);

        Assert.Equal(0, requests);
        Assert.Equal(0, paused.Result.FailedSteps);
        await test.Store.DidNotReceiveWithAnyArgs().SaveAsync(default, default, default, null, null, null, null, false, default);

        test.IsPausedDuringResolution = false;
        test.Save().Returns(new NewsRefreshOutcome(1, null, false));
        var resumed = await test.RunAsync(fetcher, test.FeedId);

        Assert.Equal(1, requests);
        Assert.Equal(1, resumed.Result.SuccessfulSteps);
    }

    [Fact]
    public async Task OnlyAnOwnedActiveFeedIsFetchedAndSavedWithTheExecutionAndLease()
    {
        var test = new Harness();
        var missing = Guid.NewGuid();
        test.SetFeed(missing, (NewsRefreshState?)null);
        var requests = new List<Uri>();
        using var fetcher = NewsFeedTests.FakeFetcher(url =>
        {
            requests.Add(url);
            return Rss();
        });
        test.Save().Returns(new NewsRefreshOutcome(1, null, false));

        var outcome = await test.RunAsync(fetcher, missing, test.FeedId);

        Assert.Equal(FeedUrl, Assert.Single(requests).AbsoluteUri);
        Assert.Equal(1, outcome.Result.SuccessfulSteps);
        Assert.Equal("1 new or updated news entry.", outcome.Message);
        await test.Store.Received(1).ReadAsync(missing, Arg.Any<CancellationToken>());
        await test.Store.Received(1).ReadCandidatesAsync(test.FeedId,
            Arg.Is<IReadOnlyCollection<FeedItem>?>(items => items != null && items.Count == 1),
            Arg.Any<Func<string?, bool>>(), Arg.Any<CancellationToken>());
        await test.Store.ReceivedWithAnyArgs(1).SaveAsync(default, default, default, null, null, null, null, false, default);
        await test.Store.Received(1).SaveAsync(test.Execution.Job.Lease, test.Job.ExecutionId, test.FeedId,
            Arg.Any<IFeedStateUpdate?>(), Arg.Is<IReadOnlyCollection<FeedItem>?>(items => items != null && items.Count == 1),
            Arg.Any<IReadOnlyDictionary<string, SourceArticle>?>(), Arg.Is<string?>(error => error == null), false, Arg.Any<CancellationToken>());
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

        await test.Store.Received(1).SaveAsync(test.Execution.Job.Lease, test.Job.ExecutionId, test.FeedId,
            null, null, null, error, transient, Arg.Any<CancellationToken>());
        await test.Queue.Received(1).CheckpointAsync(test.Job, 1, 90, Arg.Any<string>(),
            Arg.Is<JobResult>(result => result.FailedSteps == 1 && result.SuccessfulSteps == 0), default);
    }

    [Fact]
    public async Task SavesTheReaderOutcomeForTheOwnedCandidateWithoutFetchingArticleHtml()
    {
        var test = new Harness();
        var candidate = new ArticleCandidate("sample", "https://article.example.test/story", "Feed excerpt");
        var article = new SourceArticle(ArticleAvailability.FeedExcerptOnly, "Temporarily unavailable", null, Retryable: true);
        test.Store.ReadCandidatesAsync(test.FeedId, Arg.Any<IReadOnlyCollection<FeedItem>?>(),
                Arg.Any<Func<string?, bool>>(), Arg.Any<CancellationToken>())
            .Returns(new[] { candidate });
        test.Reader.ReadAsync(candidate.Url, candidate.Excerpt, Arg.Any<CancellationToken>()).Returns(article);
        test.Save().Returns(new NewsRefreshOutcome(1, null, false));
        using var fetcher = NewsFeedTests.FakeFetcher(url =>
        {
            Assert.Equal(FeedUrl, url.AbsoluteUri);
            return Rss();
        });

        await test.RunAsync(fetcher, test.FeedId);

        await test.Store.Received(1).SaveAsync(test.Execution.Job.Lease, test.Job.ExecutionId, test.FeedId,
            Arg.Any<IFeedStateUpdate?>(), Arg.Any<IReadOnlyCollection<FeedItem>?>(),
            Arg.Is<IReadOnlyDictionary<string, SourceArticle>?>(articles => articles != null && articles.Count == 1
                && articles.ContainsKey(candidate.Key) && articles[candidate.Key] == article),
            Arg.Is<string?>(error => error == null), false, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ArticlesFromSupportedPublishersUseTheFeedExcerptWithoutBeingRead()
    {
        var test = new Harness
        {
            Publishers = new(Options.Create(new NewsPublishersOptions
            {
                Publishers =
                [
                    new() { Id = "daily", Name = "Daily", Origin = "https://publisher.example.test", SignInUrl = "https://publisher.example.test/sign-in" }
                ]
            }))
        };
        var excerpt = new ArticleCandidate("excerpt", "https://publisher.example.test/a", "Feed excerpt");
        var bare = new ArticleCandidate("bare", "https://publisher.example.test/b", null);
        var open = new ArticleCandidate("open", "https://article.example.test/story", "Feed excerpt");
        var article = new SourceArticle(ArticleAvailability.FullArticle, "Readable main article retrieved.",
            new ReadableArticle("Story", "Text", null, null));
        test.Store.ReadCandidatesAsync(test.FeedId, Arg.Any<IReadOnlyCollection<FeedItem>?>(),
                Arg.Is<Func<string?, bool>>(usesExcerpt => usesExcerpt(excerpt.Url) && !usesExcerpt(open.Url)),
                Arg.Any<CancellationToken>())
            .Returns(new[] { excerpt, bare, open });
        test.Reader.ReadAsync(open.Url, open.Excerpt, Arg.Any<CancellationToken>()).Returns(article);
        IReadOnlyDictionary<string, SourceArticle>? saved = null;
        test.Store.SaveAsync(test.Execution.Job.Lease, test.Job.ExecutionId, test.FeedId, Arg.Any<IFeedStateUpdate?>(),
            Arg.Any<IReadOnlyCollection<FeedItem>?>(), Arg.Do<IReadOnlyDictionary<string, SourceArticle>?>(value => saved = value),
            Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<CancellationToken>(), Arg.Any<NewsRefreshAccess?>())
            .Returns(new NewsRefreshOutcome(1, null, false));
        using var fetcher = NewsFeedTests.FakeFetcher(_ => Rss());

        await test.RunAsync(fetcher, test.FeedId);

        Assert.Single(test.Reader.ReceivedCalls());
        Assert.NotNull(saved);
        Assert.Same(article, saved["open"]);
        Assert.Equal((ArticleAvailability.FeedExcerptOnly, NewsRefreshStore.PublisherExcerptReason),
            (saved["excerpt"].Availability, saved["excerpt"].Reason));
        Assert.Equal(ArticleAvailability.Unavailable, saved["bare"].Availability);
        Assert.All([saved["excerpt"], saved["bare"]], result => Assert.Null(result.Article));
    }

    [Fact]
    public async Task RejectedArticleCredentialsExpireAccessAndUseTheFeedExcerpt()
    {
        const string origin = "https://article.example.test";
        var test = new Harness
        {
            Publishers = new(Options.Create(new NewsPublishersOptions
            {
                Publishers = [new() { Id = "sample", Name = "Sample", Origin = origin, SignInUrl = origin + "/sign-in" }]
            }))
        };
        var revision = Guid.NewGuid();
        test.SetFeed(test.FeedId, Feed with
        {
            CredentialRevision = revision,
            ArticleAccess = new(test.FeedId, NewsCredentialUse.Article, origin, NewsCredentialStatus.Connected, false)
        });
        test.Store.ReadCandidatesAsync(test.FeedId, Arg.Any<IReadOnlyCollection<FeedItem>?>(),
                Arg.Is<Func<string?, bool>>(usesExcerpt => !usesExcerpt(origin + "/a")), Arg.Any<CancellationToken>())
            .Returns(new[] { new ArticleCandidate("a", origin + "/a", "Feed excerpt"), new ArticleCandidate("b", origin + "/b", null) });
        test.Credentials.ReadForFetchAsync(test.FeedId, revision, NewsCredentialUse.Article, origin, Arg.Any<CancellationToken>())
            .Returns(new NewsCredentialInput(NewsCredentialScheme.Bearer, null, "synthetic-article-grant"));
        test.Reader.ReadAsync(Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<NewsRequestCredential>(), Arg.Any<CancellationToken>())
            .Returns(new SourceArticle(ArticleAvailability.FeedExcerptOnly, "The publisher requires sign-in or a subscription.",
                null, CredentialOrigin: origin, AccessDenied: true));
        IReadOnlyDictionary<string, SourceArticle>? saved = null;
        NewsRefreshAccess? access = null;
        test.Store.SaveAsync(test.Execution.Job.Lease, test.Job.ExecutionId, test.FeedId, Arg.Any<IFeedStateUpdate?>(),
            Arg.Any<IReadOnlyCollection<FeedItem>?>(), Arg.Do<IReadOnlyDictionary<string, SourceArticle>?>(value => saved = value),
            Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<CancellationToken>(), Arg.Do<NewsRefreshAccess?>(value => access = value))
            .Returns(new NewsRefreshOutcome(2, null, false));
        using var fetcher = NewsFeedTests.FakeFetcher(_ => Rss());

        await test.RunAsync(fetcher, test.FeedId);

        // The first rejection blocks the credential, so the second article isn't requested with it.
        Assert.Single(test.Reader.ReceivedCalls());
        Assert.Equal(origin, access?.ExpiredArticleOrigin);
        Assert.NotNull(saved);
        Assert.Equal((ArticleAvailability.FeedExcerptOnly, NewsCredentialStore.ExpiredExcerptReason, origin),
            (saved["a"].Availability, saved["a"].Reason, saved["a"].CredentialOrigin));
        Assert.Equal((ArticleAvailability.Unavailable, NewsCredentialStore.ExpiredExcerptReason, origin),
            (saved["b"].Availability, saved["b"].Reason, saved["b"].CredentialOrigin));
    }

    [Fact]
    public async Task ReplayUsesCommittedSuccessAndRefetchesOnlyTheTransientFailure()
    {
        var test = new Harness();
        var completed = Guid.NewGuid();
        test.SetFeed(completed, Feed with
        {
            LastRefreshExecutionId = test.Job.ExecutionId, LastRefreshChangedEntries = 1
        });
        test.SetFeed(test.FeedId, Feed with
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
        Assert.Equal(FeedUrl, Assert.Single(requests).AbsoluteUri);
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

    [Fact]
    public void TheHandlerRegistersTheServicesItNeeds()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(Substitute.For<INewsRefreshStore>());
        services.AddSingleton(Substitute.For<IArticleReader>());
        services.AddSingleton(Substitute.For<INewsFetchCredentials>());
        services.AddSingleton(new PublicHttpFetcher(new HttpClient(), TimeProvider.System));
        services.AddSingleton<NewsFetchCancellation>();
        services.AddPostgresModuleServices();
        services.AddScoped(_ => Substitute.For<IUserDbContextFactory>());
        services.AddScoped(_ => Substitute.For<ICurrentUser>());
        services.AddOwnerChanges();
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());

        NewsRefreshJobHandler.AddServices(services);

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        using var scope = provider.CreateScope();
        Assert.IsType<NewsRefreshJobHandler>(scope.ServiceProvider.GetRequiredService<IJobHandler<NewsRefreshPayload>>());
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
        public ILogger<NewsRefreshJobHandler> Logger { get; } = Substitute.For<ILogger<NewsRefreshJobHandler>>();
        public INewsFetchCredentials Credentials { get; } = Substitute.For<INewsFetchCredentials>();
        public NewsFetchCancellation Cancellation { get; } = new();
        public IJobLeaseStore Queue { get; } = Substitute.For<IJobLeaseStore>();
        public Guid FeedId { get; } = Guid.NewGuid();
        public JobSnapshot Job { get; } = new()
        {
            OwnerId = Guid.NewGuid(), Id = Guid.NewGuid(), ExecutionId = Guid.NewGuid(), LeaseToken = Guid.NewGuid(), Kind = NewsJobKinds.RefreshNews
        };
        public JobContext Execution { get; private set; }
        private readonly Dictionary<Guid, NewsRefreshState?> _feeds = [];
        public bool IsPausedDuringResolution { get; set; }
        public NewsPublisherCatalog? Publishers { get; init; }
        public bool WithoutFeedProvider { get; init; }
        /// <summary>The state the user's entry was bound from, when it differs from the stored state the handler reads.</summary>
        public NewsRefreshState? BoundAs { get; init; }

        public Harness()
        {
            Execution = TestUsers.Execution(Job, Queue);
            SetFeed(FeedId, Feed);
            Store.ReadCandidatesAsync(FeedId, Arg.Any<IReadOnlyCollection<FeedItem>?>(),
                    Arg.Any<Func<string?, bool>>(), Arg.Any<CancellationToken>())
                .Returns(Array.Empty<ArticleCandidate>());
            Queue.CheckpointAsync(Job, Arg.Any<int>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<JobResult>(), default).Returns(true);
        }

        /// <summary>Sets the stored state the handler reads, and the source a user scope binds from it.</summary>
        public void SetFeed(Guid id, NewsRefreshState? state)
        {
            _feeds[id] = state;
            Store.ReadAsync(id, Arg.Any<CancellationToken>()).Returns(state);
        }

        public Task<NewsRefreshOutcome?> Save() => Store.SaveAsync(Execution.Job.Lease, Job.ExecutionId, FeedId,
            Arg.Any<IFeedStateUpdate?>(), Arg.Any<IReadOnlyCollection<FeedItem>?>(),
            Arg.Any<IReadOnlyDictionary<string, SourceArticle>?>(), Arg.Any<string?>(), Arg.Any<bool>(),
            Arg.Any<CancellationToken>(), Arg.Any<NewsRefreshAccess?>());

        public async Task<JobOutcome> RunAsync(PublicHttpFetcher fetcher, params Guid[] feeds)
        {
            using var services = TestFeedSources.Services(rss: !WithoutFeedProvider);
            var binder = TestFeedSources.Binder(Job.OwnerId, fetcher, services);
            var sources = new List<IFeedSource>();
            foreach (var id in feeds)
            {
                if ((id == FeedId && BoundAs is not null ? BoundAs : _feeds.GetValueOrDefault(id)) is not { } feed)
                {
                    continue;
                }
                var credential = feed.FeedAccess is { } access
                    && await Credentials.ReadForFetchAsync(id, feed.CredentialRevision, NewsCredentialUse.Feed, access.Origin, default) is { } input
                    ? new NewsRequestCredential(access.Origin, input, token => Credentials.IsCurrentAsync(id,
                        feed.CredentialRevision, NewsCredentialUse.Feed, access.Origin, token)) : null;
                sources.Add(TestFeedSources.As(id, await binder.BindAsync(FeedSourceKind.Feed, new Uri(FeedUrl), Guid.Empty,
                    "Feed", NullChangeToken.Singleton, default, feed.CredentialRevision, feed.FeedAccess is not null, credential,
                    IsPausedDuringResolution)));
            }
            Execution = TestUsers.Execution(Job, Queue, user: TestUsers.Features(Job.OwnerId, feeds: sources));
            return await new NewsRefreshJobHandler(Store, Reader, Logger, Credentials, Cancellation,
                    new TransientDatabaseFailureDetector(), publishers: Publishers)
                .RunAsync(new(feeds, []), Execution, default);
        }
    }
}
