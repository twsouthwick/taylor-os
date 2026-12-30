using System.Net;
using System.Text.Json;
using TayOs.Services;
using TayOs.Services.News;
using TayOs.Testing.Fakes;
using Xunit;
using static TayOs.News.Tests.NewsSourceTestHost;

namespace TayOs.News.Tests;

[Trait("Category", "Unit")]
public sealed class NewsRefreshJobTests
{
    private const string Origin = "https://feeds.example";
    private const string SignInReason = "Sign-in required. Reconnect this source to resume fetching.";
    private const string ExpiredExcerptReason = "The saved credentials for this source stopped working, so News shows the feed excerpt.";
    private const string PublisherExcerptReason = "Taylor OS doesn't sign in to this publisher, so News shows the feed excerpt.";
    private const string ArticleText = "A synthetic article about a coastal survey. The researchers compared this season's observations with a survey covering the five previous seasons.";

    [Fact]
    public async Task OnlyAFollowedActiveFeedIsReadAndItIsSavedUnderTheAttemptsLease()
    {
        // Arrange
        await using var test = new NewsSourceTestHost(_ => Rss(Items(("sample", "Example", null, "Excerpt"))));
        var id = Guid.Empty;
        var (user, stores) = await test.OpenAsync(owner => id = owner.Feeds.Seed(FeedUrl, "Feed"));
        var attempt = new Attempt(user);

        // Act
        var outcome = await test.RefreshAsync(attempt, [Guid.NewGuid(), id]);

        // Assert
        Assert.Equal((1, "1 new or updated news entry."), (outcome.Result.SuccessfulSteps, outcome.Message));
        Assert.Equal(FeedUrl, Assert.Single(Requests(test)).RequestUri!.AbsoluteUri);
        var (fence, saved, _) = Assert.Single(stores.Refresh.Saves);
        var lease = attempt.Job.Lease;
        Assert.Equal((id, new NewsRefreshFence(lease.OwnerId, lease.JobId, lease.Token, attempt.Job.ExecutionId)), (saved, fence));
        var entry = Assert.Single(await user.News.Subscriptions.ReadDigestAsync(default));
        Assert.Equal(("Example", "Excerpt"), (entry.Title, entry.Excerpt));
    }

    [Theory]
    [InlineData("fixture&amp;grant", "https://publisher.example/", "", "", "")]
    [InlineData("Synthetic", "https://publisher.example/?key=fixture&amp;grant", "", "", "")]
    [InlineData("Synthetic", "https://publisher.example/", "fixture&amp;grant", "", "")]
    [InlineData("Synthetic", "https://publisher.example/", "Example", "<link>https://external.example/?key=fixture&amp;grant</link>", "")]
    [InlineData("Synthetic", "https://publisher.example/", "Example", "<link>https://external.example/?key=fixture%26grant</link>", "")]
    [InlineData("Synthetic", "https://publisher.example/", "Example", "", "Read fixture&amp;amp;grant")]
    public async Task AFeedThatReflectsItsEscapedCredentialIsRejectedBeforeAnyEntryOrArticleIsSaved(string channelTitle, string site,
        string itemTitle, string itemLink, string excerpt)
    {
        // Arrange
        const string password = "fixture&grant";
        await using var test = new NewsSourceTestHost(_ => Rss($"""
            <rss version="2.0"><channel><title>{channelTitle}</title><link>{site}</link><description>Sample</description>
            <item><guid>sample</guid><title>{itemTitle}</title>{itemLink}<description>{excerpt}</description></item>
            </channel></rss>
            """));
        var id = Guid.Empty;
        var (user, stores) = await test.OpenAsync(owner =>
        {
            id = owner.Feeds.Seed(FeedUrl, "Feed", feedCredentialOrigin: Origin);
            owner.Credentials.Set(id, NewsCredentialUse.Feed, Origin, owner.Feeds.CredentialRevision(id),
                new(NewsCredentialScheme.Basic, "fixture", password));
        });

        // Act
        var outcome = await test.RefreshAsync(user, id);

        // Assert
        Assert.Equal(1, outcome.Result.FailedSteps);
        Assert.DoesNotContain(password, outcome.ToString());
        Assert.Equal(FeedUrl, Assert.Single(Requests(test)).RequestUri!.AbsoluteUri);
        Assert.Equal("The publisher reflected credential data in the response.", Assert.Single(await user.News.Subscriptions.ListAsync()).RefreshError);
        Assert.Empty(await user.News.Subscriptions.ReadDigestAsync(default));
        Assert.Equal(NewsCredentialStatus.Connected, Assert.Single(await user.News.Credentials.ListAsync(default)).Status);
        Assert.Null(Assert.Single(stores.Refresh.Saves).Save.Items);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.OK)]
    public async Task ARejectedFeedSignInIsExpiredWithoutRetryingOrReportingTheCredential(HttpStatusCode status)
    {
        // Arrange
        const string token = "synthetic-expired-grant";
        await using var test = new NewsSourceTestHost(_ => new HttpResponseMessage(status)
        {
            Content = new StringContent(status == HttpStatusCode.OK
                ? "<html><title>Sign in</title><form><input type=password></form></html>"
                : token)
        });
        var id = Guid.Empty;
        var (user, _) = await test.OpenAsync(owner =>
        {
            id = owner.Feeds.Seed(FeedUrl, "Feed", feedCredentialOrigin: Origin);
            owner.Credentials.Set(id, NewsCredentialUse.Feed, Origin, owner.Feeds.CredentialRevision(id),
                new(NewsCredentialScheme.Bearer, null, token));
        });
        var first = await test.RefreshAsync(user, id);

        // Act
        var second = await test.RefreshAsync(user, id);

        // Assert
        Assert.Equal((1, 0), (first.Result.FailedSteps, second.Result.FailedSteps));
        Assert.Equal(token, Assert.Single(Requests(test)).Headers.Authorization?.Parameter);
        var feed = Assert.Single(await user.News.Subscriptions.ListAsync());
        Assert.Equal((true, SignInReason), (feed.FeedSignInRequired, feed.RefreshError));
        Assert.Equal(NewsCredentialStatus.SignInRequired, Assert.Single(await user.News.Credentials.ListAsync(default)).Status);
        Assert.DoesNotContain(token, first.ToString());
        Assert.DoesNotContain(test.Logs.Messages, message => message.Contains(token, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AFeedReconnectedAfterItWasBoundIsReadAndSavedWithTheNewSignIn()
    {
        // Arrange
        await using var test = new NewsSourceTestHost(_ => Rss(Items(("sample", "Example", null, "Excerpt"))));
        var id = Guid.Empty;
        var (user, stores) = await test.OpenAsync(owner =>
        {
            id = owner.Feeds.Seed(FeedUrl, "Feed", feedCredentialOrigin: Origin);
            owner.Credentials.Set(id, NewsCredentialUse.Feed, Origin, owner.Feeds.CredentialRevision(id),
                new(NewsCredentialScheme.Bearer, null, "synthetic-old-grant"));
        });
        Assert.NotNull(await user.ReadFeedAsync(id, default));
        // Another instance saved the reconnect; its change hasn't reached this user yet.
        var revision = stores.Feeds.Reconnect(id);
        stores.Credentials.Set(id, NewsCredentialUse.Feed, Origin, revision, new(NewsCredentialScheme.Bearer, null, "synthetic-new-grant"));

        // Act
        var outcome = await test.RefreshAsync(user, id);

        // Assert
        Assert.Equal(1, outcome.Result.SuccessfulSteps);
        Assert.Equal("synthetic-new-grant", Assert.Single(Requests(test)).Headers.Authorization?.Parameter);
        Assert.Equal(revision, Assert.Single(stores.Refresh.Saves).Save.Access?.Revision);
        Assert.Equal(NewsCredentialStatus.Connected, Assert.Single(await user.News.Credentials.ListAsync(default)).Status);
    }

    [Fact]
    public async Task AReadableSignInIsKeptWhenNoProviderCanReadTheFeed()
    {
        // Arrange
        await using var test = new NewsSourceTestHost(_ => throw new InvalidOperationException("No provider should fetch."), rss: false);
        var id = Guid.Empty;
        var (user, _) = await test.OpenAsync(owner =>
        {
            id = owner.Feeds.Seed(FeedUrl, "Feed", feedCredentialOrigin: Origin);
            owner.Credentials.Set(id, NewsCredentialUse.Feed, Origin, owner.Feeds.CredentialRevision(id),
                new(NewsCredentialScheme.Bearer, null, "synthetic-token"));
        });

        // Act
        var outcome = await test.RefreshAsync(user, id);

        // Assert
        Assert.Equal(1, outcome.Result.FailedSteps);
        var feed = Assert.Single(await user.News.Subscriptions.ListAsync());
        Assert.Equal((false, "Feed sources can't be read."), (feed.FeedSignInRequired, feed.RefreshError));
        Assert.Equal(NewsCredentialStatus.Connected, Assert.Single(await user.News.Credentials.ListAsync(default)).Status);
    }

    [Fact]
    public async Task APausedFeedIsSkippedUntilItIsResumed()
    {
        // Arrange
        await using var test = new NewsSourceTestHost(_ => Rss(Items(("sample", "Example", null, "Excerpt"))));
        var id = Guid.Empty;
        var (user, _) = await test.OpenAsync(owner => id = owner.Feeds.Seed(FeedUrl, "Feed", paused: true));
        var paused = await test.RefreshAsync(user, id);
        var feed = Assert.Single(await user.News.Subscriptions.ListAsync());
        Assert.Equal(NewsEditResult.Updated, await user.News.Subscriptions.EditAsync(id, feed.Version, feed.Title, null, false));

        // Act
        var resumed = await test.RefreshAsync(user, id);

        // Assert
        Assert.Equal((0, 0), (paused.Result.SuccessfulSteps, paused.Result.FailedSteps));
        Assert.Equal(1, resumed.Result.SuccessfulSteps);
        Assert.Single(Requests(test));
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    [InlineData(HttpStatusCode.NotFound, false)]
    public async Task FeedErrorsAreCheckpointedAndOnlyTemporaryOnesRetry(HttpStatusCode status, bool transient)
    {
        // Arrange
        await using var test = new NewsSourceTestHost(_ => new HttpResponseMessage(status));
        var id = Guid.Empty;
        var (user, _) = await test.OpenAsync(owner => id = owner.Feeds.Seed(FeedUrl, "Feed"));
        var attempt = new Attempt(user);

        // Act
        var run = await Record.ExceptionAsync(() => test.RefreshAsync(attempt, [id]));

        // Assert
        if (transient)
            Assert.Equal("news_unavailable", Assert.IsType<TransientJobException>(run).ErrorCode);
        else
            Assert.Null(run);
        Assert.Equal($"The feed server returned HTTP {(int)status}.", Assert.Single(await user.News.Subscriptions.ListAsync()).RefreshError);
        var (checkpoint, progress, result) = Assert.Single(attempt.Checkpoints);
        Assert.Equal((1, 90, 1, 0), (checkpoint, progress, result.FailedSteps, result.SuccessfulSteps));
    }

    [Fact]
    public async Task AFailedRefreshKeepsTheSavedEntriesAndTheLastSuccessfulRefresh()
    {
        // Arrange
        var calls = 0;
        await using var test = new NewsSourceTestHost(_ => Interlocked.Increment(ref calls) == 1
            ? Rss(Items(("saved", "Saved headline", null, "Saved excerpt")))
            : new HttpResponseMessage(HttpStatusCode.NotFound));
        var id = Guid.Empty;
        var (user, _) = await test.OpenAsync(owner => id = owner.Feeds.Seed(FeedUrl, "Feed"));
        await test.RefreshAsync(user, id);
        var savedAt = Assert.Single(await user.News.Subscriptions.ListAsync()).LastSuccessfulRefreshAtUtc;

        // Act
        await test.RefreshAsync(user, id);

        // Assert
        Assert.NotNull(savedAt);
        var feed = Assert.Single(await user.News.Subscriptions.ListAsync());
        Assert.Equal((savedAt, "The feed server returned HTTP 404."), (feed.LastSuccessfulRefreshAtUtc, feed.RefreshError));
        Assert.Equal("Saved headline", Assert.Single(await user.News.Subscriptions.ReadDigestAsync(default)).Title);
    }

    [Fact]
    public async Task ACancelledRefreshSavesNothingItReadAndKeepsTheSavedEntries()
    {
        // Arrange
        var calls = 0;
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var test = new NewsSourceTestHost(async (_, ct) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
                return Rss(Items(("saved", "Saved headline", null, "Saved excerpt")));
            reading.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return Rss(Items(("late", "Must not be saved", null, "Cancelled")));
        });
        var id = Guid.Empty;
        var (user, owner) = await test.OpenAsync(owner => id = owner.Feeds.Seed(FeedUrl, "Feed"));
        await test.RefreshAsync(user, id);
        using var cancel = new CancellationTokenSource();
        var refresh = test.RefreshAsync(new Attempt(user), [id], ct: cancel.Token);
        await reading.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Act
        await cancel.CancelAsync();

        // Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => refresh);
        Assert.Single(owner.Refresh.Saves);
        Assert.Equal("Saved headline", Assert.Single(await user.News.Subscriptions.ReadDigestAsync(default)).Title);
    }

    [Fact]
    public async Task AnArticleThatWasTemporarilyUnavailableIsReadAgainWhenTheFeedHasNotChanged()
    {
        // Arrange
        const string article = "https://article.example/story";
        var articleRequests = 0;
        await using var test = new NewsSourceTestHost(request => request.RequestUri!.AbsoluteUri != article
            ? Rss(Items(("pending", "Pending article", article, "Feed teaser")))
            : Interlocked.Increment(ref articleRequests) == 1 ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : Article());
        var id = Guid.Empty;
        var (user, _) = await test.OpenAsync(owner => id = owner.Feeds.Seed(FeedUrl, "Feed"));
        await test.RefreshAsync(user, id);
        var unavailable = Assert.Single(await user.News.Subscriptions.ReadDigestAsync(default));

        // Act
        var outcome = await test.RefreshAsync(user, id);

        // Assert
        Assert.Equal(ArticleAvailability.FeedExcerptOnly, unavailable.ArticleStatus);
        Assert.Equal((2, "1 new or updated news entry."), (articleRequests, outcome.Message));
        var entry = Assert.Single(await user.News.Subscriptions.ReadDigestAsync(default));
        Assert.Equal(("Full article", "Feed teaser"), (entry.StatusLabel, entry.Excerpt));
    }

    [Fact]
    public async Task ArticlesFromSupportedPublishersUseTheFeedExcerptWithoutBeingRead()
    {
        // Arrange
        const string publisher = "https://publisher.example.test";
        const string open = "https://article.example/story";
        await using var test = new NewsSourceTestHost(request => request.RequestUri!.AbsoluteUri == open
            ? Article()
            : Rss(Items(("excerpt", "Excerpt", publisher + "/a", "Feed excerpt"), ("bare", "Bare", publisher + "/b", null),
                ("open", "Open", open, "Feed excerpt"))));
        await test.Publishers.AddAsync(new("daily", "Daily", publisher, publisher + "/sign-in", []), default);
        var id = Guid.Empty;
        var (user, _) = await test.OpenAsync(owner => id = owner.Feeds.Seed(FeedUrl, "Feed"));

        // Act
        await test.RefreshAsync(user, id);

        // Assert
        Assert.Equal(open, Assert.Single(Requests(test), request => request.RequestUri!.AbsoluteUri != FeedUrl).RequestUri!.AbsoluteUri);
        var digest = (await user.News.Subscriptions.ReadDigestAsync(default)).ToDictionary(entry => entry.Title);
        Assert.Equal(ArticleAvailability.FullArticle, digest["Open"].ArticleStatus);
        Assert.Equal((ArticleAvailability.FeedExcerptOnly, PublisherExcerptReason), (digest["Excerpt"].ArticleStatus, digest["Excerpt"].ArticleReason));
        Assert.Equal((ArticleAvailability.Unavailable, PublisherExcerptReason), (digest["Bare"].ArticleStatus, digest["Bare"].ArticleReason));
    }

    [Fact]
    public async Task ARejectedArticleSignInIsExpiredAndLaterArticlesUseTheFeedExcerptWithoutIt()
    {
        // Arrange
        const string articles = "https://article.example";
        await using var test = new NewsSourceTestHost(request => request.RequestUri!.GetLeftPart(UriPartial.Authority) == articles
            ? new HttpResponseMessage(HttpStatusCode.Forbidden)
            : Rss(Items(("a", "A", articles + "/a", "Feed excerpt"), ("b", "B", articles + "/b", null))));
        var id = Guid.Empty;
        var (user, _) = await test.OpenAsync(owner =>
        {
            id = owner.Feeds.Seed(FeedUrl, "Feed");
            // Saving a sign-in gives the feed a new credential revision.
            owner.Credentials.Set(id, NewsCredentialUse.Article, articles, owner.Feeds.Reconnect(id),
                new(NewsCredentialScheme.Bearer, null, "synthetic-article-grant"));
        });

        // Act
        await test.RefreshAsync(user, id);

        // Assert
        Assert.Single(Requests(test), request => request.RequestUri!.GetLeftPart(UriPartial.Authority) == articles);
        Assert.Equal(NewsCredentialStatus.SignInRequired, Assert.Single(await user.News.Credentials.ListAsync(default)).Status);
        var digest = (await user.News.Subscriptions.ReadDigestAsync(default)).ToDictionary(entry => entry.Title);
        Assert.Equal((ArticleAvailability.FeedExcerptOnly, ExpiredExcerptReason, articles),
            (digest["A"].ArticleStatus, digest["A"].ArticleReason, digest["A"].ArticleCredentialOrigin));
        Assert.Equal((ArticleAvailability.Unavailable, ExpiredExcerptReason, articles),
            (digest["B"].ArticleStatus, digest["B"].ArticleReason, digest["B"].ArticleCredentialOrigin));
    }

    [Fact]
    public async Task APrivateFeedAndItsArticlesUseSeparateSignInsThatNeverReachTheDigestOrLogs()
    {
        // Arrange
        const string articles = "https://private-article.example";
        const string feedToken = "synthetic-feed-grant";
        const string articleToken = "synthetic-article-grant";
        var (feedRequests, articleRequests) = (0, 0);
        await using var test = new NewsSourceTestHost(request =>
        {
            if (request.RequestUri!.GetLeftPart(UriPartial.Authority) != articles)
            {
                Assert.Equal(feedToken, request.Headers.Authorization?.Parameter);
                var story = Interlocked.Increment(ref feedRequests);
                return Rss(Items(($"story-{story}", $"Story {story}", $"{articles}/story-{story}", $"Excerpt {story}")));
            }
            Assert.Equal(articleToken, request.Headers.Authorization?.Parameter);
            return Interlocked.Increment(ref articleRequests) == 1
                ? Article() : new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent(articleToken) };
        });
        var id = Guid.Empty;
        var (user, _) = await test.OpenAsync(owner =>
        {
            id = owner.Feeds.Seed(FeedUrl, "Feed", feedCredentialOrigin: Origin);
            var revision = owner.Feeds.CredentialRevision(id);
            owner.Credentials.Set(id, NewsCredentialUse.Feed, Origin, revision, new(NewsCredentialScheme.Bearer, null, feedToken));
            owner.Credentials.Set(id, NewsCredentialUse.Article, articles, revision, new(NewsCredentialScheme.Bearer, null, articleToken));
        });

        // Act
        var outcomes = new List<JobOutcome>();
        for (var run = 0; run < 3; run++)
            outcomes.Add(await test.RefreshAsync(user, id));

        // Assert
        // The first article is read with its sign-in; the publisher rejects the second, so the third isn't requested.
        Assert.Equal(2, articleRequests);
        Assert.All(outcomes, outcome => Assert.Equal(0, outcome.Result.FailedSteps));
        Assert.Equal(NewsCredentialStatus.SignInRequired,
            Assert.Single(await user.News.Credentials.ListAsync(default), view => view.Use == NewsCredentialUse.Article).Status);
        var digest = (await user.News.Subscriptions.ReadDigestAsync(default)).ToDictionary(entry => entry.Title);
        Assert.Equal((ArticleAvailability.FullArticle, true), (digest["Story 1"].ArticleStatus, digest["Story 1"].FromPrivateFeed));
        Assert.All([digest["Story 2"], digest["Story 3"]], entry =>
            Assert.Equal(("Feed excerpt only", ExpiredExcerptReason, true), (entry.StatusLabel, entry.ArticleReason, entry.FromPrivateFeed)));
        foreach (var token in new[] { feedToken, articleToken })
        {
            Assert.DoesNotContain(token, JsonSerializer.Serialize(digest));
            Assert.DoesNotContain(outcomes, outcome => outcome.ToString().Contains(token, StringComparison.Ordinal));
            Assert.DoesNotContain(test.Logs.Messages, message => message.Contains(token, StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task AReplayedAttemptReusesCommittedSavesAndRereadsOnlyTheTemporaryFailure()
    {
        // Arrange
        const string doneUrl = "https://feeds.example/done.xml";
        await using var test = new NewsSourceTestHost(_ => Rss(Items(("sample", "Example", null, "Excerpt"))));
        var (done, failed) = (Guid.Empty, Guid.Empty);
        var (user, stores) = await test.OpenAsync(owner =>
        {
            done = owner.Feeds.Seed(doneUrl, "Done");
            failed = owner.Feeds.Seed(FeedUrl, "Failed");
        });
        var attempt = new Attempt(user);
        stores.Refresh.SeedRefreshed(done, attempt.Job.ExecutionId, attempt.Job.Id, 1);
        stores.Refresh.SeedRefreshed(failed, attempt.Job.ExecutionId, attempt.Job.Id, 0, "Temporary failure.", errorIsTransient: true);

        // Act
        var outcome = await test.RefreshAsync(attempt, [done, failed]);

        // Assert
        Assert.Equal((2, "2 new or updated news entries."), (outcome.Result.SuccessfulSteps, outcome.Message));
        Assert.Equal(FeedUrl, Assert.Single(Requests(test)).RequestUri!.AbsoluteUri);
    }

    [Fact]
    public async Task LosingTheLeaseAtSaveStopsTheRefreshWithoutACheckpoint()
    {
        // Arrange
        await using var test = new NewsSourceTestHost(_ => Rss(Items(("sample", "Example", null, "Excerpt"))));
        var id = Guid.Empty;
        var (user, stores) = await test.OpenAsync(owner => id = owner.Feeds.Seed(FeedUrl, "Feed"));
        stores.Refresh.LeaseHeld = _ => false;
        var attempt = new Attempt(user);

        // Act
        var run = await Record.ExceptionAsync(() => test.RefreshAsync(attempt, [id]));

        // Assert
        Assert.IsType<OperationCanceledException>(run, exactMatch: false);
        Assert.Empty(attempt.Checkpoints);
        Assert.Empty(await user.News.Subscriptions.ReadDigestAsync(default));
    }

    [Fact]
    public async Task ATemporaryDatabaseFailureRetriesTheJobWithoutACheckpoint()
    {
        // Arrange
        await using var test = new NewsSourceTestHost(_ => Rss(Items(("sample", "Example", null, "Excerpt"))));
        var id = Guid.Empty;
        var (user, stores) = await test.OpenAsync(owner => id = owner.Feeds.Seed(FeedUrl, "Feed"));
        stores.Refresh.NextSaveFailure = new SyntheticDatabaseOutage();
        var attempt = new Attempt(user);

        // Act
        var run = await Record.ExceptionAsync(() => test.RefreshAsync(attempt, [id]));

        // Assert
        Assert.Equal("database_unavailable", Assert.IsType<TransientJobException>(run).ErrorCode);
        Assert.Empty(attempt.Checkpoints);
    }

    [Fact]
    public async Task RevokingAFeedsSignInCancelsItsReadAndDiscardsTheResult()
    {
        // Arrange
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var test = new NewsSourceTestHost(async (request, ct) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return Rss();
        });
        var id = Guid.Empty;
        var (user, stores) = await test.OpenAsync(owner => id = owner.Feeds.Seed(FeedUrl, "Feed"));
        var run = test.RefreshAsync(user, id);
        await started.Task;

        // Act
        // Revoking a sign-in writes through the database credential store, which has no public contract yet, so this
        // cancels the read the way that revoke does.
        test.Host.Services.GetRequiredService<NewsFetchCancellation>().Cancel(user.Id, id);
        var outcome = await run;

        // Assert
        Assert.Equal((0, 0), (outcome.Result.SuccessfulSteps, outcome.Result.FailedSteps));
        Assert.Empty(stores.Refresh.Saves);
    }

    private static IEnumerable<ScriptedHttpHandler.CapturedRequest> Requests(NewsSourceTestHost test) =>
        test.Http.Requests.Where(request => request.RequestUri!.AbsolutePath != "/robots.txt");

    private static string Items(params (string Key, string Title, string? Link, string? Excerpt)[] items) => $"""
        <rss version="2.0"><channel><title>Synthetic feed</title><link>https://publisher.example/</link><description>Sample</description>
        {string.Concat(items.Select(item => $"<item><guid>{item.Key}</guid><title>{item.Title}</title>"
            + (item.Link is null ? "" : $"<link>{item.Link}</link>")
            + (item.Excerpt is null ? "" : $"<description>{item.Excerpt}</description>") + "</item>"))}
        </channel></rss>
        """;

    private static HttpResponseMessage Article(string? title = null) => new(HttpStatusCode.OK)
    {
        Content = new StringContent($"<article>{(title is null ? "" : $"<h1>{title}</h1>")}<p>{ArticleText}</p></article>",
            System.Text.Encoding.UTF8, "text/html")
    };
}
