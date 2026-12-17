using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using TayOs.Services;
using TayOs.Services.News;
using Xunit;

namespace TayOs.Tests;

public sealed class NewsArticleTests
{
    private const string Url = "https://article.example/story?test-token=synthetic-secret";
    private const string Lead = "The coastal survey tracked changes in nesting grounds for a third year. Volunteers collected observations from every site in the program.";
    private const string Body = Lead + " The researchers compared this season's observations with a survey covering the five previous seasons.";

    [Fact]
    public async Task ExtractsMainTextAndMetadataWithoutRequestingPageResources()
    {
        var requests = new List<string>();
        using var fetcher = NewsFeedTests.FakeFetcher(uri =>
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

        var result = await ArticleReader.ReadAsync(fetcher, Url, Lead, default);

        Assert.Equal(ArticleAvailability.FullArticle, result.Availability);
        var article = Assert.IsType<ReadableArticle>(result.Article);
        Assert.Equal(("Coastal survey", "Synthetic Writer", DateTimeOffset.Parse("2026-12-17T06:30:00Z")),
            (article.Title, article.Author, article.PublishedAtUtc));
        Assert.Equal(Lead + "\n\nThe researchers compared this season's observations with previous seasons.", result.SummaryInput(Lead));
        Assert.Equal([Url], requests);
    }

    [Theory]
    [InlineData("<title>Sign in to read</title><form><input type=password></form>", true)]
    [InlineData("<title>Accept cookies</title><main><p>before you continue</p></main>", false)]
    [InlineData("<title>Just a moment</title><form id=challenge-form></form>", false)]
    [InlineData("<article><p>" + Body + " Continue reading...</p></article>", false)]
    [InlineData("<article><p>" + Body + "</p>", false)]
    [InlineData("<article><p>" + Lead + "</p></article>", false)]
    [InlineData("<article><p>" + Body + "</p><a rel=next>Part 2</a></article>", false)]
    public async Task WallsAndTruncatedArticlesNeverSupplySummaryText(string html, bool signIn)
    {
        using var fetcher = NewsFeedTests.FakeFetcher(_ => Html(html));
        var result = await ArticleReader.ReadAsync(fetcher, Url, Lead, default);
        Assert.Equal(signIn ? ArticleAvailability.SignInRequired : ArticleAvailability.FeedExcerptOnly, result.Availability);
        Assert.Null(result.Article);
        Assert.Equal(Lead, result.SummaryInput(Lead));
        Assert.NotEmpty(result.Reason);
    }

    [Fact]
    public async Task OversizedAndPartialArticleTextIsNotStored()
    {
        using var fetcher = NewsFeedTests.FakeFetcher(uri => uri.AbsolutePath == "/partial"
            ? Html($"<article><p>{Body}</p></article>", HttpStatusCode.PartialContent)
            : Html($"<article><p>{new string('x', ArticleReader.MaxTextLength + 1)}</p></article>"));

        foreach (var path in new[] { "/partial", "/long" })
        {
            var result = await ArticleReader.ReadAsync(fetcher, $"https://article.example{path}", null, default);
            Assert.Equal(ArticleAvailability.Unavailable, result.Availability);
            Assert.Null(result.Article);
        }
    }

    [Fact]
    public async Task CrossOriginRedirectChecksTargetCrawlPolicyWithoutForwardingValidators()
    {
        var requests = new List<(string Host, string Path)>();
        using var fetcher = NewsFeedTests.FakeFetcher((request, _) =>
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
        using var fetcher = NewsFeedTests.FakeFetcher(uri =>
        {
            requests.Add(uri.Host);
            return uri.Host == "article.example"
                ? new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Headers = { RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromMinutes(1)) }
                }
                : Html($"<article><p>{Body}</p></article>");
        });

        Assert.True((await ArticleReader.ReadAsync(fetcher, Url, Lead, default)).Retryable);
        Assert.Contains("requested a pause", (await ArticleReader.ReadAsync(fetcher, Url, Lead, default)).Reason);
        Assert.Equal(ArticleAvailability.FullArticle,
            (await ArticleReader.ReadAsync(fetcher, "https://other.example/story", Lead, default)).Availability);
        Assert.Equal(["article.example", "other.example"], requests);
    }

    [Fact]
    public async Task CapsParallelOperationsAndSpacesRequestsToTheSameOrigin()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var full = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new ConcurrentQueue<long>();
        var spacing = TimeSpan.FromMilliseconds(50);
        using var fetcher = NewsFeedTests.FakeFetcher(async (_, ct) =>
        {
            started.Enqueue(Stopwatch.GetTimestamp());
            if (started.Count == PublicHttpFetcher.MaxConcurrent)
            {
                full.TrySetResult();
            }
            await release.Task.WaitAsync(ct);
            return Html($"<article><p>{Body}</p></article>");
        }, minimumSpacing: spacing);

        var requests = Enumerable.Range(0, PublicHttpFetcher.MaxConcurrent + 1)
            .Select(index => fetcher.FetchAsync(new Uri($"https://article.example/{index}"), default)).ToArray();
        try
        {
            await full.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(PublicHttpFetcher.MaxConcurrent, started.Count);
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(requests);
        }
        Assert.Equal(requests.Length, started.Count);
        Assert.All(started.Zip(started.Skip(1)), pair =>
            Assert.True(Stopwatch.GetElapsedTime(pair.First, pair.Second) >= TimeSpan.FromMilliseconds(40)));
    }

    private static HttpResponseMessage Html(string html, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(html, Encoding.UTF8, "text/html") };
}
