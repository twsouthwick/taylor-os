using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Channels;
using TayOs.Services;
using TayOs.Services.News;
using Xunit;
using static TayOs.News.Tests.NewsSourceTestHost;

namespace TayOs.News.Tests;

/// <summary>Articles as News's refresh job reads and saves them, and the public fetcher's limits on those reads.</summary>
[Trait("Category", "Unit")]
public sealed class NewsArticleReadTests
{
    private const string Url = "https://article.example/story?test-token=synthetic-secret";
    private const string Lead = "The coastal survey tracked changes in nesting grounds for a third year. Volunteers collected observations from every site in the program.";
    private const string Body = Lead + " The researchers compared this season's observations with a survey covering the five previous seasons.";
    private const string ArticleOrigin = "https://article.example";
    private const string ReflectedResponse = "The publisher reflected credential data in the response.";
    private const int MaxTextLength = 32_768;

    [Fact]
    public async Task AnArticleReadWithItsSignInIsSavedAsAFullArticleFromThatSignInsOrigin()
    {
        // Arrange
        await using var test = new NewsSourceTestHost(Respond(request =>
        {
            Assert.Equal("synthetic-article-grant", request.Headers.Authorization?.Parameter);
            return Html($"<meta itemprop='isAccessibleForFree' content='false'><article><p>{Body}</p></article>");
        }, Item("story", Url, Lead)));

        // Act
        var (article, _) = await ReadAsync(test, signIn: new(NewsCredentialScheme.Bearer, null, "synthetic-article-grant"));

        // Assert
        // A signed-in article keeps its origin, so the digest summarizes its feed excerpt rather than the article.
        Assert.Equal((ArticleAvailability.FullArticle, ArticleOrigin, Body),
            (article["story"].Availability, article["story"].CredentialOrigin, article["story"].Article?.Text));
        Assert.DoesNotContain("synthetic-article-grant", article["story"].ToString());
    }

    [Theory]
    [InlineData("<meta property='og:title' content='fixture&amp;grant'>", "")]
    [InlineData("<meta name='author' content='fixture&amp;grant'>", "")]
    [InlineData("", " The publisher returned fixture&amp;grant.")]
    public async Task AnArticleThatReflectsItsEscapedSignInIsNotSavedInTextOrMetadata(string metadata, string paragraph)
    {
        // Arrange
        const string password = "fixture&grant";
        await using var test = new NewsSourceTestHost(Respond(_ => Html($"{metadata}<article><p>{Body}{paragraph}</p></article>"),
            Item("story", Url, Lead)));

        // Act
        var (articles, _) = await ReadAsync(test, signIn: new(NewsCredentialScheme.Basic, "fixture", password));

        // Assert
        var article = articles["story"];
        Assert.Equal((ArticleAvailability.FeedExcerptOnly, ReflectedResponse, null),
            (article.Availability, article.Reason, article.Article));
        Assert.DoesNotContain(password, article.ToString());
    }

    [Fact]
    public async Task AnArticlesMainTextAndMetadataAreSavedWithoutRequestingItsPageResources()
    {
        // Arrange
        await using var test = new NewsSourceTestHost(Respond(_ => Html($"""
            <html><head><title>Fallback</title><meta property="og:title" content="Coastal survey">
            <meta name="author" content="Synthetic Writer"><meta property="article:published_time" content="2026-12-17T06:30:00Z">
            <script src="/never.js"></script></head><body><nav>Navigation noise</nav>
            <article><p>{Lead}</p><p>The researchers compared this season's observations with previous seasons.</p>
            <aside><p>Promotional noise</p></aside><img src="/never.png"><script>Script noise</script>
            <a href="/not-the-entry">Related story</a></article></body></html>
            """), Item("story", Url, Lead)));

        // Act
        var (articles, _) = await ReadAsync(test);

        // Assert
        var article = articles["story"];
        Assert.Equal(ArticleAvailability.FullArticle, article.Availability);
        var readable = Assert.IsType<ReadableArticle>(article.Article);
        Assert.Equal(("Coastal survey", "Synthetic Writer", DateTimeOffset.Parse("2026-12-17T06:30:00Z")),
            (readable.Title, readable.Author, readable.PublishedAtUtc));
        Assert.Equal(Lead + "\n\nThe researchers compared this season's observations with previous seasons.", readable.Text);
        Assert.Equal([Url], ArticleRequests(test));
    }

    [Theory]
    [InlineData("<form hidden><input type=password></form>")]
    [InlineData("<div aria-hidden=true><div role=dialog>Sign in to read<input type=password></div></div>")]
    [InlineData("<dialog>Sign in to read<form><input type=password></form></dialog>")]
    [InlineData("<div style='display: none !important'><form><input type=password></form></div>")]
    [InlineData("<aside><form>Sign in to comment<input type=password></form></aside>")]
    [InlineData("<div role=dialog aria-modal=true>Sign in to save this story<form><input type=password></form></div>")]
    [InlineData("<div role=dialog aria-modal=true>Sign in to read the comments<form><input type=password></form></div>")]
    public async Task HiddenOrOptionalSignInUiDoesNotStopAnArticleBeingRead(string optionalLogin)
    {
        // Arrange
        await using var test = new NewsSourceTestHost(Respond(_ => Html($"{optionalLogin}<article><p>{Body}</p></article>"),
            Item("story", Url, Lead)));

        // Act
        var (articles, _) = await ReadAsync(test);

        // Assert
        Assert.Equal((ArticleAvailability.FullArticle, Body), (articles["story"].Availability, articles["story"].Article?.Text));
    }

    [Fact]
    public async Task AnArticleBodyThatIsItselfAParagraphIsRead()
    {
        // Arrange
        await using var test = new NewsSourceTestHost(Respond(_ => Html($"<p itemprop='articleBody'>{Body}</p>"),
            Item("story", Url, Lead)));

        // Act
        var (articles, _) = await ReadAsync(test);

        // Assert
        Assert.Equal((ArticleAvailability.FullArticle, Body), (articles["story"].Availability, articles["story"].Article?.Text));
    }

    [Fact]
    public async Task DirectContainerProseAndNestedBlocksAreKeptInOrderWithoutDuplicates()
    {
        // Arrange
        await using var test = new NewsSourceTestHost(Respond(_ => Html($"""
            <div itemprop="articleBody"><p>{Lead}</p>
            <div>The coast has <a href="/not-the-entry">changed</a> considerably.<p>Several more sites are open this season.</p>Counts will continue next year.</div>
            <section>No impact on surrounding areas was reported.</section></div>
            """), Item("story", Url, "Coastal survey update")));

        // Act
        var (articles, _) = await ReadAsync(test);

        // Assert
        Assert.Equal(ArticleAvailability.FullArticle, articles["story"].Availability);
        Assert.Equal($"{Lead}\n\nThe coast has changed considerably.\n\nSeveral more sites are open this season."
            + "\n\nCounts will continue next year.\n\nNo impact on surrounding areas was reported.",
            articles["story"].Article?.Text);
    }

    [Fact]
    public async Task WhitespaceIsCleanedAcrossInlineNodesAndOversizedLinkOnlyBlocksAreLeftOut()
    {
        // Arrange
        var longLink = new string('x', MaxTextLength + 1);
        await using var test = new NewsSourceTestHost(Respond(_ => Html(
            $"<article><p>{Body}</p><p> \t<a>{longLink}</a>&nbsp;</p>"
            + "<p>&nbsp; <a>Field</a><span>work</span>\t<em>&nbsp;</em> resumed\n <a>today</a>.\t</p></article>"),
            Item("story", Url, Lead)));

        // Act
        var (articles, _) = await ReadAsync(test);

        // Assert
        Assert.Equal((ArticleAvailability.FullArticle, $"{Body}\n\nFieldwork resumed today."),
            (articles["story"].Availability, articles["story"].Article?.Text));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task CleanedTextAndBlockSeparatorsCountTowardTheArticleStorageLimit(int excess)
    {
        // Arrange
        var secondBlock = new string('x', MaxTextLength - Body.Length - 2 + excess);
        await using var test = new NewsSourceTestHost(Respond(_ => Html(
            $"<article><p>{Body}</p><p> <strong>{secondBlock}</strong>&nbsp; </p></article>"), Item("story", Url, Lead)));

        // Act
        var (articles, _) = await ReadAsync(test);

        // Assert
        var article = articles["story"];
        if (excess == 0)
        {
            Assert.Equal((ArticleAvailability.FullArticle, $"{Body}\n\n{secondBlock}"), (article.Availability, article.Article?.Text));
        }
        else
        {
            Assert.Equal((ArticleAvailability.FeedExcerptOnly, null), (article.Availability, article.Article));
            Assert.Contains("exceeds the storage limit", article.Reason);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("<!-- </div> -->")]
    [InlineData("<script>const closingTag = '</div>';</script>")]
    [InlineData("<span title='</div>'></span>")]
    [InlineData("<template></div></template>")]
    public async Task NestedClosingTagsAndMarkupTextDoNotCompleteATruncatedArticleBody(string fakeClose)
    {
        // Arrange
        await using var test = new NewsSourceTestHost(Respond(_ => Html(
            $"<div itemprop='articleBody'><div><p>{Body}</p></div>{fakeClose}<p>Reporting from the coast"), Item("story", Url, Lead)));

        // Act
        var (articles, _) = await ReadAsync(test);

        // Assert
        var article = articles["story"];
        Assert.Equal((ArticleAvailability.FeedExcerptOnly, null), (article.Availability, article.Article));
        Assert.Contains("incomplete", article.Reason);
    }

    [Theory]
    [InlineData("<title>Sign in to read</title><form><input type=password></form>", true)]
    [InlineData("<title>Sign in</title><form><input type=password></form>", true)]
    [InlineData("<div role=dialog aria-modal=true>Sign in to read the full article</div>", true)]
    [InlineData("<title>Accept cookies</title><main><p>before you continue</p></main>", false)]
    [InlineData("<title>Just a moment</title><form id=challenge-form></form>", false)]
    [InlineData("<article><p>" + Body + " Continue reading...</p></article>", false)]
    [InlineData("<article><p>" + Body + "</p>", false)]
    [InlineData("<article><p>" + Lead + "</p></article>", false)]
    [InlineData("<article><p>" + Body + "</p><a rel=next>Part 2</a></article>", false)]
    public async Task WallsAndTruncatedArticlesNeverSupplyArticleText(string html, bool signIn)
    {
        // Arrange
        await using var test = new NewsSourceTestHost(Respond(_ => Html(html), Item("story", Url, Lead)));

        // Act
        // Without a saved sign-in there's nothing to sign in to, so a sign-in wall uses the feed excerpt.
        var (anonymous, _) = await ReadAsync(test);
        var (signedIn, credentials) = await ReadAsync(test, signIn: new(NewsCredentialScheme.Bearer, null, "synthetic-article-grant"));

        // Assert
        Assert.Equal((ArticleAvailability.FeedExcerptOnly, signIn, null),
            (anonymous["story"].Availability, anonymous["story"].AccessDenied, anonymous["story"].Article));
        Assert.NotEmpty(anonymous["story"].Reason);
        // A wall that rejects a saved sign-in expires it; the article uses the feed excerpt either way.
        Assert.Equal((ArticleAvailability.FeedExcerptOnly, null), (signedIn["story"].Availability, signedIn["story"].Article));
        Assert.Equal(signIn ? NewsCredentialStatus.SignInRequired : NewsCredentialStatus.Connected,
            Assert.Single(await credentials.ListAsync(default)).Status);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.PaymentRequired)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task AGatedArticleWithoutASignInUsesTheFeedExcerptOrIsUnavailableWithoutOne(HttpStatusCode status)
    {
        // Arrange
        await using var test = new NewsSourceTestHost(Respond(_ => new HttpResponseMessage(status),
            Item("story", Url, Lead), Item("bare", ArticleOrigin + "/bare", null)));

        // Act
        var (articles, _) = await ReadAsync(test);

        // Assert
        Assert.Equal((ArticleAvailability.FeedExcerptOnly, true), (articles["story"].Availability, articles["story"].AccessDenied));
        Assert.Equal(ArticleAvailability.Unavailable, articles["bare"].Availability);
    }

    [Fact]
    public async Task OversizedAndPartialArticleTextIsNotSaved()
    {
        // Arrange
        await using var test = new NewsSourceTestHost(Respond(request => request.RequestUri!.AbsolutePath == "/partial"
            ? Html($"<article><p>{Body}</p></article>", HttpStatusCode.PartialContent)
            : Html($"<article><p>{new string('x', MaxTextLength + 1)}</p></article>"),
            Item("partial", ArticleOrigin + "/partial", null), Item("long", ArticleOrigin + "/long", null)));

        // Act
        var (articles, _) = await ReadAsync(test);

        // Assert
        Assert.All(articles.Values, article => Assert.Equal((ArticleAvailability.Unavailable, null), (article.Availability, article.Article)));
        Assert.Equal(2, articles.Count);
    }

    [Fact]
    public async Task CrawlRulesUseTheNamedGroupAndLongestMatchIncludingEncodedPathsAndTheirCrawlDelay()
    {
        // Arrange
        var delay = TimeSpan.FromSeconds(2.5);
        var tick = TimeSpan.FromMilliseconds(1);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var started = Channel.CreateUnbounded<(string Path, DateTimeOffset At)>();
        NewsSourceTestHost? host = null;
        await using var test = host = new NewsSourceTestHost(request =>
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath == "/robots.txt")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                        User-agent: *
                        Disallow: /
                        User-agent: TaylorOS
                        Disallow: /news/*
                        Allow: /news/public$
                        Crawl-delay: 2.5
                        User-agent: tayloros
                        Disallow: /caf%C3%A9
                        """, Encoding.UTF8, "text/plain")
                };
            }
            started.Writer.TryWrite((uri.PathAndQuery, host!.Clock.GetUtcNow()));
            return Rss();
        }, robots: true);
        test.Clock.Spaced = true;
        var (user, _) = await test.OpenAsync();
        var validator = user.News.FeedValidator;
        // The robots.txt request starts now and counts toward the crawl delay.
        var robotsStart = test.Clock.GetUtcNow();

        // Act
        var disallowed = new List<Exception?>();
        foreach (var path in new[] { "/news/public?key=fixture", "/news/other", "/caf%c3%a9" })
            disallowed.Add(await Record.ExceptionAsync(() => validator.ValidateFeedAsync(ArticleOrigin + path, timeout.Token)));
        var starts = new List<(string Path, DateTimeOffset At)>();
        var stalled = new List<bool>();
        foreach (var path in new[] { "/outside", "/news/public" })
        {
            var validation = validator.ValidateFeedAsync(ArticleOrigin + path, timeout.Token);
            test.Clock.Advance(delay - tick);
            stalled.Add(!started.Reader.TryPeek(out _));
            test.Clock.Advance(tick);
            starts.Add(await started.Reader.ReadAsync(timeout.Token));
            await validation;
        }

        // Assert
        Assert.All(disallowed, error => Assert.Contains("robots.txt disallows", Assert.IsType<FeedInputException>(error).Message));
        Assert.All(stalled, stall => Assert.True(stall));
        // The named group's crawl delay, not the default one-second spacing, separates requests to the origin.
        Assert.Equal([("/outside", robotsStart + delay), ("/news/public", robotsStart + delay + delay)], starts);
    }

    [Fact]
    public async Task RetryAfterPausesOnlyTheOriginThatRequestedIt()
    {
        // Arrange
        var feeds = 0;
        await using var test = new NewsSourceTestHost(request =>
        {
            var uri = request.RequestUri!;
            if (uri.AbsoluteUri == FeedUrl)
            {
                return Interlocked.Increment(ref feeds) == 1
                    ? Rss(Feed(Item("paused", ArticleOrigin + "/a", Lead), Item("other", "https://other.example/story", Lead)))
                    : Rss(Feed(Item("paused", ArticleOrigin + "/a", Lead), Item("other", "https://other.example/story", Lead),
                        Item("later", ArticleOrigin + "/b", Lead)));
            }
            return uri.Host == "article.example"
                ? new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(1)) } }
                : Html($"<article><p>{Body}</p></article>");
        });
        var id = Guid.Empty;
        var (user, stores) = await test.OpenAsync(owner => id = owner.Feeds.Seed(FeedUrl, "Feed"));
        await test.RefreshAsync(user, id);

        // Act
        await test.RefreshAsync(user, id);

        // Assert
        var (first, second) = (ByTitle(stores.Refresh.Saves[0].Save), ByTitle(stores.Refresh.Saves[1].Save));
        Assert.True(first["paused"].Retryable);
        Assert.Equal(ArticleAvailability.FullArticle, first["other"].Availability);
        Assert.Contains("requested a pause", second["later"].Reason);
        Assert.Equal(["article.example", "other.example"], ArticleRequests(test).Select(url => new Uri(url).Host).Order());
    }

    [Fact]
    public async Task ParallelReadsAreCappedAndRequestsToTheSameOriginAreSpaced()
    {
        // Arrange
        var spacing = TimeSpan.FromSeconds(1);
        var tick = TimeSpan.FromMilliseconds(1);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = Channel.CreateUnbounded<DateTimeOffset>();
        NewsSourceTestHost? host = null;
        await using var test = host = new NewsSourceTestHost(async (_, ct) =>
        {
            started.Writer.TryWrite(host!.Clock.GetUtcNow());
            await release.Task.WaitAsync(ct);
            return Rss();
        });
        test.Clock.Spaced = true;
        var (user, _) = await test.OpenAsync();
        var validations = new List<Task>();
        void Validate(int index) =>
            validations.Add(user.News.FeedValidator.ValidateFeedAsync($"{ArticleOrigin}/{index}", timeout.Token));

        // Act
        var starts = new List<DateTimeOffset>();
        var stalled = new List<bool>();
        var previousStart = test.Clock.GetUtcNow();
        var intervals = new List<TimeSpan>();
        try
        {
            // The initial robots.txt request starts at the current time and counts toward spacing.
            for (var index = 0; index < 4; index++)
            {
                Validate(index);
                test.Clock.Advance(spacing - tick);
                stalled.Add(!started.Reader.TryPeek(out _));
                test.Clock.Advance(tick);
                var start = await started.Reader.ReadAsync(timeout.Token);
                intervals.Add(start - previousStart);
                previousStart = start;
            }

            // Spacing has elapsed, but all request slots are still occupied.
            test.Clock.Advance(spacing);
            Validate(4);
            stalled.Add(!started.Reader.TryPeek(out _));
            release.SetResult();
            starts.Add(await started.Reader.ReadAsync(timeout.Token));
            await Task.WhenAll(validations);
        }
        finally
        {
            await timeout.CancelAsync();
            await Task.WhenAll(validations).ConfigureAwait(
                ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }

        // Assert
        Assert.All(stalled, stall => Assert.True(stall));
        Assert.All(intervals, interval => Assert.Equal(spacing, interval));
        Assert.Equal(test.Clock.GetUtcNow(), Assert.Single(starts));
    }

    private static Func<HttpRequestMessage, HttpResponseMessage> Respond(Func<HttpRequestMessage, HttpResponseMessage> article,
        params string[] items) =>
        request => request.RequestUri!.AbsoluteUri == FeedUrl ? Rss(Feed(items)) : article(request);

    /// <summary>Refreshes a new owner's feed once, with an article sign-in when given, and returns the saved articles.</summary>
    private static async Task<(IReadOnlyDictionary<string, SourceArticle> Articles, INewsCredentialReader Credentials)> ReadAsync(
        NewsSourceTestHost test, NewsCredentialInput? signIn = null)
    {
        var id = Guid.Empty;
        var (user, stores) = await test.OpenAsync(owner =>
        {
            id = owner.Feeds.Seed(FeedUrl, "Feed");
            if (signIn is not null)
                owner.Credentials.Set(id, NewsCredentialUse.Article, ArticleOrigin, owner.Feeds.Reconnect(id), signIn);
        });
        await test.RefreshAsync(user, id);
        return (ByTitle(Assert.Single(stores.Refresh.Saves).Save), user.News.Credentials);
    }

    /// <summary>A refresh's saved articles by their entry's title, which these feeds set to the entry's guid.</summary>
    private static Dictionary<string, SourceArticle> ByTitle(NewsRefreshSave save) =>
        save.Items!.Where(item => save.Articles!.ContainsKey(item.Key)).ToDictionary(item => item.Title, item => save.Articles![item.Key]);

    private static IEnumerable<string> ArticleRequests(NewsSourceTestHost test) => test.Http.Requests
        .Where(request => request.RequestUri!.AbsoluteUri != FeedUrl && request.RequestUri.AbsolutePath != "/robots.txt")
        .Select(request => request.RequestUri!.AbsoluteUri);

    private static string Item(string key, string link, string? excerpt) =>
        $"<item><guid>{key}</guid><title>{key}</title><link>{System.Security.SecurityElement.Escape(link)}</link>"
        + (excerpt is null ? "" : $"<description>{excerpt}</description>") + "</item>";

    private static string Feed(params string[] items) => $"""
        <rss version="2.0"><channel><title>Synthetic feed</title><link>https://publisher.example/</link><description>Sample</description>
        {string.Concat(items)}</channel></rss>
        """;

    private static HttpResponseMessage Html(string html, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(html, Encoding.UTF8, "text/html") };
}
