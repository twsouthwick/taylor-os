using System.Net;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Time.Testing;
using TayOs.Services;
using TayOs.Services.News;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class NewsArticleTests
{
    private const string Url = "https://article.example/story?test-token=synthetic-secret";
    private const string Lead = "The coastal survey tracked changes in nesting grounds for a third year. Volunteers collected observations from every site in the program.";
    private const string Body = Lead + " The researchers compared this season's observations with a survey covering the five previous seasons.";

    [Fact]
    public async Task AuthenticatedArticleCanBeReadButItsDefaultSummaryInputIsTheExcerpt()
    {
        const string origin = "https://article.example";
        var credential = new NewsRequestCredential(origin, new(NewsCredentialScheme.Bearer, null, "synthetic-article-grant"));
        using var fetcher = TestFetchers.FakeFetcher((request, _) =>
        {
            Assert.Equal("synthetic-article-grant", request.Headers.Authorization?.Parameter);
            return Task.FromResult(Html($"<meta itemprop='isAccessibleForFree' content='false'><article><p>{Body}</p></article>"));
        });

        var result = await new ArticleReader(fetcher).ReadAsync(origin + "/story", Lead, credential, default);

        Assert.Equal(ArticleAvailability.FullArticle, result.Availability);
        Assert.Equal(origin, result.CredentialOrigin);
        Assert.Equal(Body, result.Article?.Text);
        Assert.Equal(Lead, result.SummaryInput(Lead));
        Assert.DoesNotContain("synthetic-article-grant", result.ToString());
    }

    [Theory]
    [InlineData("<meta property='og:title' content='fixture&amp;grant'>", "")]
    [InlineData("<meta name='author' content='fixture&amp;grant'>", "")]
    [InlineData("", " The publisher returned fixture&amp;grant.")]
    public async Task EscapedArticleCredentialIsNotReturnedInTextOrMetadata(string metadata, string paragraph)
    {
        const string origin = "https://article.example";
        const string password = "fixture&grant";
        var credential = new NewsRequestCredential(origin, new(NewsCredentialScheme.Basic, "fixture", password));
        using var fetcher = TestFetchers.FakeFetcher(_ => Html($"{metadata}<article><p>{Body}{paragraph}</p></article>"));

        var result = await new ArticleReader(fetcher).ReadAsync(origin + "/story", Lead, credential, default);

        Assert.Equal(ArticleAvailability.FeedExcerptOnly, result.Availability);
        Assert.Equal(NewsRequestCredential.ReflectedResponse, result.Reason);
        Assert.Null(result.Article);
        Assert.Equal(Lead, result.SummaryInput(Lead));
        Assert.DoesNotContain(password, result.ToString());
    }

    [Fact]
    public async Task ExtractsMainTextAndMetadataWithoutRequestingPageResources()
    {
        var requests = new List<string>();
        using var fetcher = TestFetchers.FakeFetcher(uri =>
        {
            requests.Add(uri.AbsoluteUri);
            return Html($"""
                <html><head><title>Fallback</title><meta property="og:title" content="Coastal survey">
                <meta name="author" content="Synthetic Writer"><meta property="article:published_time" content="2026-12-17T06:30:00Z">
                <script src="/never.js"></script></head><body><nav>Navigation noise</nav>
                <article><p>{Lead}</p><p>The researchers compared this season's observations with previous seasons.</p>
                <aside><p>Promotional noise</p></aside><img src="/never.png"><script>Script noise</script>
                <a href="/not-the-entry">Related story</a></article></body></html>
                """);
        });

        var result = await new ArticleReader(fetcher).ReadAsync(Url, Lead, default);

        Assert.Equal(ArticleAvailability.FullArticle, result.Availability);
        var article = Assert.IsType<ReadableArticle>(result.Article);
        Assert.Equal(("Coastal survey", "Synthetic Writer", DateTimeOffset.Parse("2026-12-17T06:30:00Z")),
            (article.Title, article.Author, article.PublishedAtUtc));
        Assert.Equal(Lead + "\n\nThe researchers compared this season's observations with previous seasons.", result.SummaryInput(Lead));
        Assert.Equal([Url], requests);
    }

    [Theory]
    [InlineData("<form hidden><input type=password></form>")]
    [InlineData("<div aria-hidden=true><div role=dialog>Sign in to read<input type=password></div></div>")]
    [InlineData("<dialog>Sign in to read<form><input type=password></form></dialog>")]
    [InlineData("<div style='display: none !important'><form><input type=password></form></div>")]
    [InlineData("<aside><form>Sign in to comment<input type=password></form></aside>")]
    [InlineData("<div role=dialog aria-modal=true>Sign in to save this story<form><input type=password></form></div>")]
    [InlineData("<div role=dialog aria-modal=true>Sign in to read the comments<form><input type=password></form></div>")]
    public async Task HiddenOrOptionalLoginUiDoesNotBlockAReadableArticle(string optionalLogin)
    {
        using var fetcher = TestFetchers.FakeFetcher(_ => Html($"{optionalLogin}<article><p>{Body}</p></article>"));

        var result = await new ArticleReader(fetcher).ReadAsync(Url, Lead, default);

        Assert.Equal(ArticleAvailability.FullArticle, result.Availability);
        Assert.Equal(Body, result.SummaryInput(Lead));
    }

    [Fact]
    public async Task ExtractsTextWhenTheArticleBodyIsItselfAParagraph()
    {
        using var fetcher = TestFetchers.FakeFetcher(_ => Html($"<p itemprop='articleBody'>{Body}</p>"));

        var result = await new ArticleReader(fetcher).ReadAsync(Url, Lead, default);

        Assert.Equal(ArticleAvailability.FullArticle, result.Availability);
        Assert.Equal(Body, result.SummaryInput(Lead));
    }

    [Fact]
    public async Task KeepsDirectContainerProseAndNestedBlocksInOrderWithoutDuplicates()
    {
        using var fetcher = TestFetchers.FakeFetcher(_ => Html($"""
            <div itemprop="articleBody"><p>{Lead}</p>
            <div>The coast has <a href="/not-the-entry">changed</a> considerably.<p>Several more sites are open this season.</p>Counts will continue next year.</div>
            <section>No impact on surrounding areas was reported.</section></div>
            """));

        var result = await new ArticleReader(fetcher).ReadAsync(Url, "Coastal survey update", default);

        Assert.Equal(ArticleAvailability.FullArticle, result.Availability);
        Assert.Equal($"{Lead}\n\nThe coast has changed considerably.\n\nSeveral more sites are open this season."
            + "\n\nCounts will continue next year.\n\nNo impact on surrounding areas was reported.",
            result.SummaryInput(null));
    }

    [Fact]
    public async Task CleansWhitespaceAcrossInlineNodesAndOmitsOversizedLinkOnlyBlocks()
    {
        var longLink = new string('x', ArticleReader.MaxTextLength + 1);
        using var fetcher = TestFetchers.FakeFetcher(_ => Html(
            $"<article><p>{Body}</p><p> \t<a>{longLink}</a>&nbsp;</p>"
            + "<p>&nbsp; <a>Field</a><span>work</span>\t<em>&nbsp;</em> resumed\n <a>today</a>.\t</p></article>"));

        var result = await new ArticleReader(fetcher).ReadAsync(Url, Lead, default);

        Assert.Equal(ArticleAvailability.FullArticle, result.Availability);
        Assert.Equal($"{Body}\n\nFieldwork resumed today.", result.Article?.Text);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task CountsCleanedTextAndBlockSeparatorsTowardStorageLimit(int excess)
    {
        var secondBlock = new string('x', ArticleReader.MaxTextLength - Body.Length - 2 + excess);
        using var fetcher = TestFetchers.FakeFetcher(_ => Html(
            $"<article><p>{Body}</p><p> <strong>{secondBlock}</strong>&nbsp; </p></article>"));

        var result = await new ArticleReader(fetcher).ReadAsync(Url, Lead, default);

        if (excess == 0)
        {
            Assert.Equal(ArticleAvailability.FullArticle, result.Availability);
            Assert.Equal($"{Body}\n\n{secondBlock}", result.Article?.Text);
        }
        else
        {
            Assert.Equal(ArticleAvailability.FeedExcerptOnly, result.Availability);
            Assert.Contains("exceeds the storage limit", result.Reason);
            Assert.Null(result.Article);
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
        using var fetcher = TestFetchers.FakeFetcher(_ => Html(
            $"<div itemprop='articleBody'><div><p>{Body}</p></div>{fakeClose}<p>Reporting from the coast"));

        var result = await new ArticleReader(fetcher).ReadAsync(Url, Lead, default);

        Assert.Equal(ArticleAvailability.FeedExcerptOnly, result.Availability);
        Assert.Contains("incomplete", result.Reason);
        Assert.Equal(Lead, result.SummaryInput(Lead));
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
    public async Task WallsAndTruncatedArticlesNeverSupplySummaryText(string html, bool signIn)
    {
        using var fetcher = TestFetchers.FakeFetcher(_ => Html(html));
        var reader = new ArticleReader(fetcher);

        // Without saved article credentials there is nothing to sign in to, so a sign-in wall uses the feed excerpt.
        var result = await reader.ReadAsync(Url, Lead, default);
        Assert.Equal(ArticleAvailability.FeedExcerptOnly, result.Availability);
        Assert.Equal(signIn, result.AccessDenied);
        Assert.Null(result.Article);
        Assert.Equal(Lead, result.SummaryInput(Lead));
        Assert.NotEmpty(result.Reason);

        var credential = new NewsRequestCredential("https://article.example", new(NewsCredentialScheme.Bearer, null, "synthetic-article-grant"));
        var credentialed = await reader.ReadAsync(Url, Lead, credential, default);
        // Rejected article credentials also use the feed excerpt; the refresh then expires them.
        Assert.Equal((ArticleAvailability.FeedExcerptOnly, signIn), (credentialed.Availability, credentialed.AccessDenied));
        Assert.Null(credentialed.Article);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.PaymentRequired)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task AGatedArticleWithoutCredentialsUsesTheFeedExcerpt(HttpStatusCode status)
    {
        using var fetcher = TestFetchers.FakeFetcher(_ => new HttpResponseMessage(status));
        var reader = new ArticleReader(fetcher);

        var gated = await reader.ReadAsync(Url, Lead, default);
        Assert.Equal((ArticleAvailability.FeedExcerptOnly, true), (gated.Availability, gated.AccessDenied));
        Assert.Equal(ArticleAvailability.Unavailable, (await reader.ReadAsync(Url, null, default)).Availability);
    }

    [Fact]
    public async Task OversizedAndPartialArticleTextIsNotStored()
    {
        using var fetcher = TestFetchers.FakeFetcher(uri => uri.AbsolutePath == "/partial"
            ? Html($"<article><p>{Body}</p></article>", HttpStatusCode.PartialContent)
            : Html($"<article><p>{new string('x', ArticleReader.MaxTextLength + 1)}</p></article>"));

        var reader = new ArticleReader(fetcher);
        foreach (var path in new[] { "/partial", "/long" })
        {
            var result = await reader.ReadAsync($"https://article.example{path}", null, default);
            Assert.Equal(ArticleAvailability.Unavailable, result.Availability);
            Assert.Null(result.Article);
        }
    }

    [Fact]
    public async Task CrossOriginRedirectChecksTargetCrawlPolicyWithoutForwardingValidators()
    {
        var requests = new List<(string Host, string Path)>();
        using var fetcher = TestFetchers.FakeFetcher((request, _) =>
        {
            var uri = request.RequestUri!;
            requests.Add((uri.Host, uri.AbsolutePath));
            Assert.Contains(PublicHttpFetcher.Crawler, request.Headers.UserAgent.ToString());
            Assert.False(request.Headers.Contains("Referer"));
            if (uri.AbsolutePath == "/story")
            {
                Assert.Single(request.Headers.IfNoneMatch);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Redirect)
                {
                    Headers = { Location = new Uri("https://redirect.example/private?key=private-fixture") }
                });
            }
            Assert.Empty(request.Headers.IfNoneMatch);
            return Task.FromResult(uri.Host == "redirect.example"
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("User-agent: *\nDisallow: /private\n", Encoding.UTF8, "text/plain")
                }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }, serveRobots: true);

        var error = await Assert.ThrowsAsync<FeedInputException>(() =>
            fetcher.FetchAsync(new Uri(Url), default, new FeedValidators(Url, "\"private-validator\"", null)));
        Assert.Contains("robots.txt disallows", error.Message);
        Assert.DoesNotContain("synthetic-secret", error.Message);
        Assert.DoesNotContain("private-fixture", error.Message);
        Assert.Equal([("article.example", "/robots.txt"), ("article.example", "/story"), ("redirect.example", "/robots.txt")], requests);
    }

    [Fact]
    public void CrawlRulesUseTheNamedGroupAndLongestMatchIncludingEncodedPaths()
    {
        var rules = RobotsPolicy.Parse(Encoding.UTF8.GetBytes("""
            User-agent: *
            Disallow: /
            User-agent: TaylorOS
            Disallow: /news/*
            Allow: /news/public$
            Crawl-delay: 2.5
            User-agent: tayloros
            Disallow: /caf%C3%A9
            """));
        Assert.True(rules.Allows("/outside"));
        Assert.True(rules.Allows("/news/public"));
        Assert.False(rules.Allows("/news/public?key=fixture"));
        Assert.False(rules.Allows("/caf%c3%a9"));
        Assert.Equal(TimeSpan.FromSeconds(2.5), rules.Delay);
    }

    [Fact]
    public async Task RetryAfterPausesOnlyTheOriginThatRequestedIt()
    {
        var requests = new List<string>();
        using var fetcher = TestFetchers.FakeFetcher(uri =>
        {
            requests.Add(uri.Host);
            return uri.Host == "article.example"
                ? new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Headers = { RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromMinutes(1)) }
                }
                : Html($"<article><p>{Body}</p></article>");
        });

        var reader = new ArticleReader(fetcher);
        Assert.True((await reader.ReadAsync(Url, Lead, default)).Retryable);
        Assert.Contains("requested a pause", (await reader.ReadAsync(Url, Lead, default)).Reason);
        Assert.Equal(ArticleAvailability.FullArticle,
            (await reader.ReadAsync("https://other.example/story", Lead, default)).Availability);
        Assert.Equal(["article.example", "other.example"], requests);
    }

    [Fact]
    public async Task CapsParallelOperationsAndSpacesRequestsToTheSameOrigin()
    {
        var clock = new FakeTimeProvider();
        var spacing = TimeSpan.FromMilliseconds(50);
        var tick = TimeSpan.FromMilliseconds(1);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = Channel.CreateUnbounded<DateTimeOffset>();
        using var fetcher = TestFetchers.FakeFetcher(async (_, ct) =>
        {
            started.Writer.TryWrite(clock.GetUtcNow());
            await release.Task.WaitAsync(ct);
            return Html($"<article><p>{Body}</p></article>");
        }, minimumSpacing: spacing, timeProvider: clock);

        var requests = new List<Task>();
        void Fetch(int index) =>
            requests.Add(fetcher.FetchAsync(new Uri($"https://article.example/{index}"), timeout.Token));
        try
        {
            // The initial robots.txt request starts at the current time and counts toward spacing.
            var previousStart = clock.GetUtcNow();
            for (var index = 0; index < PublicHttpFetcher.MaxConcurrent; index++)
            {
                Fetch(index);
                clock.Advance(spacing - tick);
                Assert.False(started.Reader.TryPeek(out _));

                clock.Advance(tick);
                var start = await started.Reader.ReadAsync(timeout.Token);
                Assert.Equal(spacing, start - previousStart);
                previousStart = start;
            }

            // Spacing has elapsed, but all request slots are still occupied.
            clock.Advance(spacing);
            Fetch(PublicHttpFetcher.MaxConcurrent);
            Assert.False(started.Reader.TryPeek(out _));

            release.SetResult();
            Assert.Equal(clock.GetUtcNow(), await started.Reader.ReadAsync(timeout.Token));
            await Task.WhenAll(requests);
        }
        finally
        {
            await timeout.CancelAsync();
            await Task.WhenAll(requests).ConfigureAwait(
                ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
    }

    private static HttpResponseMessage Html(string html, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(html, Encoding.UTF8, "text/html") };
}
