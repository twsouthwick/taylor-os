using System.Net;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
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
        test.Store.ReadAsync(test.FeedId, Arg.Any<CancellationToken>()).Returns(Feed with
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
        await test.Store.DidNotReceiveWithAnyArgs().ReadCandidatesAsync(default, null, default);
        await test.Store.Received(1).SaveAsync(test.Execution.Lease, test.Job.ExecutionId, test.FeedId,
            null, null, null, NewsRequestCredential.ReflectedResponse, false,
            Arg.Any<CancellationToken>(), new NewsRefreshAccess(revision, false, origin, null), Arg.Any<IReadOnlyCollection<PublisherSessionFence>?>());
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
        test.Store.ReadAsync(test.FeedId, Arg.Any<CancellationToken>()).Returns(state);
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
        await test.Store.Received(1).SaveAsync(test.Execution.Lease, test.Job.ExecutionId, test.FeedId,
            null, null, null, NewsCredentialStore.SignInReason, false,
            Arg.Any<CancellationToken>(), new NewsRefreshAccess(revision, true, origin, null), Arg.Any<IReadOnlyCollection<PublisherSessionFence>?>());
        test.Store.ReadAsync(test.FeedId, Arg.Any<CancellationToken>()).Returns(state with { FeedSignInRequired = true });
        await test.RunAsync(fetcher, test.FeedId);
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task AReadableCredentialIsNotExpiredWhenNoProviderCanReadTheFeed()
    {
        const string origin = "https://news.example.test";
        var test = new Harness { WithoutFeedProvider = true };
        var revision = Guid.NewGuid();
        test.Store.ReadAsync(test.FeedId, Arg.Any<CancellationToken>()).Returns(Feed with
        {
            CredentialRevision = revision,
            FeedAccess = new(test.FeedId, NewsCredentialUse.Feed, origin, NewsCredentialStatus.Connected, false)
        });
        test.Credentials.ReadForFetchAsync(test.FeedId, revision, NewsCredentialUse.Feed, origin,
            Arg.Any<CancellationToken>()).Returns(new NewsCredentialInput(NewsCredentialScheme.Bearer, null, "synthetic-token"));
        test.Save().Returns(new NewsRefreshOutcome(0, "Feed sources can't be read.", false));
        using var fetcher = NewsFeedTests.FakeFetcher(_ => throw new InvalidOperationException("No provider should fetch."));

        await test.RunAsync(fetcher, test.FeedId);

        await test.Store.Received(1).SaveAsync(test.Execution.Lease, test.Job.ExecutionId, test.FeedId,
            null, null, null, Arg.Is<string?>(error => error != NewsCredentialStore.SignInReason), false,
            Arg.Any<CancellationToken>(), Arg.Is<NewsRefreshAccess?>(access => access == null || !access.FeedSignInRequired),
            Arg.Any<IReadOnlyCollection<PublisherSessionFence>?>());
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
        test.Store.ReadAsync(missing, Arg.Any<CancellationToken>()).Returns((NewsRefreshState?)null);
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
            Arg.Is<IReadOnlyCollection<FeedItem>?>(items => items != null && items.Count == 1), Arg.Any<CancellationToken>());
        await test.Store.ReceivedWithAnyArgs(1).SaveAsync(default, default, default, null, null, null, null, false, default);
        await test.Store.Received(1).SaveAsync(test.Execution.Lease, test.Job.ExecutionId, test.FeedId,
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

        await test.Store.Received(1).SaveAsync(test.Execution.Lease, test.Job.ExecutionId, test.FeedId,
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
        test.Store.ReadCandidatesAsync(test.FeedId, Arg.Any<IReadOnlyCollection<FeedItem>?>(), Arg.Any<CancellationToken>())
            .Returns(new[] { candidate });
        test.Reader.ReadAsync(candidate.Url, candidate.Excerpt, Arg.Any<CancellationToken>()).Returns(article);
        test.Save().Returns(new NewsRefreshOutcome(1, null, false));
        using var fetcher = NewsFeedTests.FakeFetcher(url =>
        {
            Assert.Equal(FeedUrl, url.AbsoluteUri);
            return Rss();
        });

        await test.RunAsync(fetcher, test.FeedId);

        await test.Store.Received(1).SaveAsync(test.Execution.Lease, test.Job.ExecutionId, test.FeedId,
            Arg.Any<IFeedStateUpdate?>(), Arg.Any<IReadOnlyCollection<FeedItem>?>(),
            Arg.Is<IReadOnlyDictionary<string, SourceArticle>?>(articles => articles != null && articles.Count == 1
                && articles.ContainsKey(candidate.Key) && articles[candidate.Key] == article),
            Arg.Is<string?>(error => error == null), false, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReplayUsesCommittedSuccessAndRefetchesOnlyTheTransientFailure()
    {
        var test = new Harness();
        var completed = Guid.NewGuid();
        test.Store.ReadAsync(completed, Arg.Any<CancellationToken>()).Returns(Feed with
        {
            LastRefreshExecutionId = test.Job.ExecutionId, LastRefreshChangedEntries = 1
        });
        test.Store.ReadAsync(test.FeedId, Arg.Any<CancellationToken>()).Returns(Feed with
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
    public async Task ASignInFailureStopsUsingThePublisherSessionAndExpiresItWithTheSave()
    {
        var test = new Harness();
        var revision = Guid.NewGuid();
        var first = new ArticleCandidate("first", PublisherOrigin + "/one", "First excerpt");
        var second = new ArticleCandidate("second", PublisherOrigin + "/two", "Second excerpt");
        var other = new ArticleCandidate("other", "https://other.example.test/story", "Other excerpt");
        test.Store.ReadCandidatesAsync(test.FeedId, Arg.Any<IReadOnlyCollection<FeedItem>?>(), Arg.Any<CancellationToken>())
            .Returns(new[] { first, second, other });
        test.PublisherSessions.ReadForFetchAsync("fixture-news", PublisherOrigin, Arg.Any<CancellationToken>())
            .Returns(new NewsPublisherFetchSession(revision,
                [new("session", "synthetic-session-value", "publisher.example.test", "/", null, true, true)]));
        NewsRequestCredential? used = null;
        test.Reader.ReadAsync(first.Url, first.Excerpt, Arg.Do<NewsRequestCredential>(credential => used = credential), Arg.Any<CancellationToken>())
            .Returns(new SourceArticle(ArticleAvailability.SignInRequired, "The publisher requires sign-in or a subscription.", null));
        test.Reader.ReadAsync(other.Url, other.Excerpt, Arg.Any<CancellationToken>())
            .Returns(new SourceArticle(ArticleAvailability.FeedExcerptOnly, "Public", null));
        IReadOnlyDictionary<string, SourceArticle>? saved = null;
        IReadOnlyCollection<PublisherSessionFence>? expired = null;
        test.Store.SaveAsync(test.Execution.Lease, test.Job.ExecutionId, test.FeedId, Arg.Any<IFeedStateUpdate?>(),
                Arg.Any<IReadOnlyCollection<FeedItem>?>(), Arg.Do<IReadOnlyDictionary<string, SourceArticle>?>(articles => saved = articles),
                Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<CancellationToken>(), Arg.Any<NewsRefreshAccess?>(),
                Arg.Do<IReadOnlyCollection<PublisherSessionFence>?>(sessions => expired = sessions))
            .Returns(new NewsRefreshOutcome(3, null, false));
        using var fetcher = NewsFeedTests.FakeFetcher(_ => Rss());

        await test.RunAsync(fetcher, test.FeedId);

        Assert.Equal(PublisherOrigin, used?.Origin);
        await test.Reader.DidNotReceive().ReadAsync(second.Url, Arg.Any<string?>(), Arg.Any<NewsRequestCredential>(), Arg.Any<CancellationToken>());
        await test.Reader.DidNotReceive().ReadAsync(second.Url, Arg.Any<string?>(), Arg.Any<CancellationToken>());
        Assert.NotNull(saved);
        foreach (var key in new[] { first.Key, second.Key })
        {
            Assert.Equal(ArticleAvailability.SignInRequired, saved[key].Availability);
            Assert.Equal(NewsPublisherSessionStore.SignInReason, saved[key].Reason);
            Assert.Equal("fixture-news", saved[key].PublisherId);
            Assert.Equal(PublisherOrigin, saved[key].CredentialOrigin);
            Assert.Equal(new PublisherSessionFence("fixture-news", revision), saved[key].Fence);
        }
        Assert.Null(saved[other.Key].PublisherId);
        Assert.Null(saved[other.Key].Fence);
        // The store expires the session in the transaction that saves these results, not in a separate call.
        Assert.Equal([new PublisherSessionFence("fixture-news", revision)], expired);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WithoutASessionAPublisherArticleIsReadPubliclyAndFencedToNoSession(bool ownerAdded)
    {
        var test = new Harness();
        var publisher = "fixture-news";
        if (ownerAdded)
        {
            // The same publisher added by this owner at runtime is used for their refresh.
            publisher = "custom-fixture";
            var entries = Substitute.For<INewsPublisherEntries>();
            entries.ListAsync(Arg.Any<CancellationToken>()).Returns(
                [new NewsPublisherEntry(publisher, "Fixture News", PublisherOrigin, PublisherOrigin + "/sign-in", [])]);
            test.Publishers = new(Microsoft.Extensions.Options.Options.Create(new NewsPublishersOptions()), entries);
        }
        var candidate = new ArticleCandidate("story", PublisherOrigin + "/story", "Excerpt");
        test.Store.ReadCandidatesAsync(test.FeedId, Arg.Any<IReadOnlyCollection<FeedItem>?>(), Arg.Any<CancellationToken>())
            .Returns(new[] { candidate });
        test.PublisherSessions.ReadForFetchAsync(publisher, PublisherOrigin, Arg.Any<CancellationToken>())
            .Returns((NewsPublisherFetchSession?)null);
        test.Reader.ReadAsync(candidate.Url, candidate.Excerpt, Arg.Any<CancellationToken>())
            .Returns(new SourceArticle(ArticleAvailability.FeedExcerptOnly, "The page had no readable article.", null));
        IReadOnlyDictionary<string, SourceArticle>? saved = null;
        IReadOnlyCollection<PublisherSessionFence>? expired = null;
        test.Store.SaveAsync(test.Execution.Lease, test.Job.ExecutionId, test.FeedId, Arg.Any<IFeedStateUpdate?>(),
                Arg.Any<IReadOnlyCollection<FeedItem>?>(), Arg.Do<IReadOnlyDictionary<string, SourceArticle>?>(articles => saved = articles),
                Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<CancellationToken>(), Arg.Any<NewsRefreshAccess?>(),
                Arg.Do<IReadOnlyCollection<PublisherSessionFence>?>(sessions => expired = sessions))
            .Returns(new NewsRefreshOutcome(1, null, false));
        using var fetcher = NewsFeedTests.FakeFetcher(_ => Rss());

        await test.RunAsync(fetcher, test.FeedId);

        await test.Reader.DidNotReceiveWithAnyArgs().ReadAsync(default, default, default(NewsRequestCredential)!, default);
        // If the owner signs in before this result is saved, the store drops it so the next refresh reads it signed in.
        Assert.Equal(new PublisherSessionFence(publisher, null), saved?[candidate.Key].Fence);
        Assert.Null(saved?[candidate.Key].PublisherId);
        Assert.Null(expired);
        await test.PublisherSessions.Received(1).ReadForFetchAsync(publisher, PublisherOrigin, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task EachFeedSeesPublishersAddedEarlierInTheSameRun()
    {
        var test = new Harness();
        var later = Guid.NewGuid();
        var entries = Substitute.For<INewsPublisherEntries>();
        // The owner adds the publisher while the first feed is refreshing.
        entries.ListAsync(Arg.Any<CancellationToken>()).Returns(
            [], [new NewsPublisherEntry("custom-fixture", "Fixture News", PublisherOrigin, PublisherOrigin + "/sign-in", [])]);
        test.Publishers = new(Microsoft.Extensions.Options.Options.Create(new NewsPublishersOptions()), entries);
        var candidate = new ArticleCandidate("story", PublisherOrigin + "/story", "Excerpt");
        test.Store.ReadAsync(later, Arg.Any<CancellationToken>()).Returns(Feed);
        test.Store.ReadCandidatesAsync(later, Arg.Any<IReadOnlyCollection<FeedItem>?>(), Arg.Any<CancellationToken>())
            .Returns(new[] { candidate });
        test.Reader.ReadAsync(candidate.Url, candidate.Excerpt, Arg.Any<CancellationToken>())
            .Returns(new SourceArticle(ArticleAvailability.FeedExcerptOnly, "Public", null));
        using var fetcher = NewsFeedTests.FakeFetcher(_ => Rss());

        await test.RunAsync(fetcher, test.FeedId, later);

        await entries.Received(2).ListAsync(Arg.Any<CancellationToken>());
        await test.PublisherSessions.Received(1).ReadForFetchAsync("custom-fixture", PublisherOrigin,
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task EveryRunExpiresLapsedSessionsEvenWithoutArticlesToRead()
    {
        var test = new Harness();
        using var fetcher = NewsFeedTests.FakeFetcher(_ => Rss());

        await test.RunAsync(fetcher);

        await test.PublisherSessions.Received(1).ExpireDueAsync(Arg.Any<CancellationToken>());
    }
    [Fact]
    public void TheHandlerRegistersThePublisherServicesItNeeds()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(Substitute.For<INewsRefreshStore>());
        services.AddSingleton(Substitute.For<IArticleReader>());
        services.AddSingleton(Substitute.For<INewsFetchCredentials>());
        services.AddSingleton(new PublicHttpFetcher(new HttpClient(), TimeProvider.System));
        services.AddSingleton<NewsFetchCancellation>();
        services.AddScoped(_ => Substitute.For<IUserDbContextFactory>());
        services.AddScoped(_ => Substitute.For<ICurrentUser>());
        services.AddOwnerChanges();
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());

        NewsRefreshJobHandler.AddServices(services);

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        using var scope = provider.CreateScope();
        Assert.IsType<NewsRefreshJobHandler>(scope.ServiceProvider.GetRequiredService<IJobHandler<NewsRefreshPayload>>());
    }

    private const string PublisherOrigin = "https://publisher.example.test";

    internal static NewsPublisherCatalog Catalog() => new(Microsoft.Extensions.Options.Options.Create(new NewsPublishersOptions
    {
        Publishers = [new() { Id = "fixture-news", Name = "Fixture News", Origin = PublisherOrigin, SignInUrl = PublisherOrigin + "/sign-in" }]
    }));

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
            OwnerId = Guid.NewGuid(), Id = Guid.NewGuid(), ExecutionId = Guid.NewGuid(), LeaseToken = Guid.NewGuid(), Kind = JobKind.RefreshNews
        };
        public JobExecution Execution { get; }
        public bool IsPausedDuringResolution { get; set; }
        public bool WithoutFeedProvider { get; init; }

        public Harness()
        {
            Execution = new(Job, Queue);
            Store.ReadAsync(FeedId, Arg.Any<CancellationToken>()).Returns(Feed);
            Store.ReadCandidatesAsync(FeedId, Arg.Any<IReadOnlyCollection<FeedItem>?>(), Arg.Any<CancellationToken>())
                .Returns(Array.Empty<ArticleCandidate>());
            Queue.CheckpointAsync(Job, Arg.Any<int>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<JobResult>(), default).Returns(true);
        }

        public Task<NewsRefreshOutcome?> Save() => Store.SaveAsync(Execution.Lease, Job.ExecutionId, FeedId,
            Arg.Any<IFeedStateUpdate?>(), Arg.Any<IReadOnlyCollection<FeedItem>?>(),
            Arg.Any<IReadOnlyDictionary<string, SourceArticle>?>(), Arg.Any<string?>(), Arg.Any<bool>(),
            Arg.Any<CancellationToken>(), Arg.Any<NewsRefreshAccess?>(), Arg.Any<IReadOnlyCollection<PublisherSessionFence>?>());

        public async Task<JobOutcome> RunAsync(PublicHttpFetcher fetcher, params Guid[] feeds)
        {
            using var services = WithoutFeedProvider ? new ServiceCollection().BuildServiceProvider() : TestFeedSources.Services();
            var binder = TestFeedSources.Binder(Job.OwnerId, fetcher, services);
            var sources = Substitute.For<IFeedSourceResolver>();
            sources.GetAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(async call =>
            {
                var id = call.Arg<Guid>();
                var ct = call.Arg<CancellationToken>();
                var feed = await Store.ReadAsync(id, ct);
                if (feed is null) return null;
                var credential = feed.FeedAccess is { } access
                    ? await FeedSourceResolver.ReadCredentialAsync(Credentials, id, feed.CredentialRevision, access.Origin, ct)
                    : null;
                return binder.Bind(FeedSourceKind.Feed, new Uri(FeedUrl),
                    credentialRequired: feed.FeedAccess is not null, credential: credential, paused: IsPausedDuringResolution);
            });
            return await new NewsRefreshJobHandler(Store, sources, Reader, Logger, Credentials, Cancellation, Publishers, PublisherSessions)
                .RunAsync(new(feeds), Execution, default);
        }

        public NewsPublisherCatalog Publishers { get; set; } = Catalog();
        public INewsPublisherSessions PublisherSessions { get; } = Substitute.For<INewsPublisherSessions>();
    }
}
