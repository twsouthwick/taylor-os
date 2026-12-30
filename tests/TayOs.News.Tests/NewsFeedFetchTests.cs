using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using TayOs.Feeds;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Services.News;
using TayOs.Testing.Fakes;
using Xunit;

namespace TayOs.News.Tests;

/// <summary>
/// News's feed fetch, used as a feed provider uses it: a link on a followed feed's chain calls
/// <see cref="IFeedFeatureContext.FetchAsync"/>, which News binds to the feed's owner, URL and sign-in. Scripted
/// responses replace the network handler, and the host's clock drives deadlines, pauses and robots.txt expiry.
/// </summary>
[Trait("Category", "Unit")]
public sealed class NewsFeedFetchTests
{
    private const string Origin = "https://feeds.example";
    private const string FeedUrl = "https://feeds.example/feed.xml";
    private const int MaxBytes = FeedAddress.MaxDocumentBytes;
    // News's fixed per-request deadline.
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(NewsCredentialScheme.Basic, "Basic", "Zml4dHVyZTpzeW50aGV0aWMtcHJpdmF0ZS1ncmFudA==")]
    [InlineData(NewsCredentialScheme.Bearer, "Bearer", "synthetic-private-grant")]
    public async Task CredentialStaysOnTheOriginalHttpsOriginAndNeverReattaches(NewsCredentialScheme scheme,
        string schemeName, string parameter)
    {
        // Arrange
        var contentRequests = new List<string>();
        await using var test = Host(request =>
        {
            var url = request.RequestUri!;
            if (url.AbsolutePath == "/robots.txt")
            {
                Assert.Null(request.Headers.Authorization);
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            contentRequests.Add(url.AbsoluteUri);
            Assert.DoesNotContain("synthetic-private-grant", url.AbsoluteUri);
            if (url.AbsolutePath is "/feed.xml" or "/same")
            {
                Assert.Equal(new AuthenticationHeaderValue(schemeName, parameter), request.Headers.Authorization);
            }
            else
            {
                Assert.Null(request.Headers.Authorization);
            }
            var next = url.AbsolutePath switch
            {
                "/feed.xml" => "/same",
                "/same" => "https://feeds.example:8443/other",
                "/other" => "https://feeds.example/final",
                _ => null
            };
            return next is not null ? Redirect(next) : Ok(new StringContent("<rss/>"));
        }, robots: true);
        var (user, feed) = await FollowAsync(test, FeedUrl, new(scheme, "fixture", "synthetic-private-grant"));

        // Act
        var response = await FetchAsync(user, feed);

        // Assert
        Assert.Equal(4, contentRequests.Count);
        Assert.Equal("https://feeds.example/final", response.FinalUrl.AbsoluteUri);
    }

    [Theory]
    [InlineData("http://feeds.example/insecure")]
    [InlineData("https://external.example/synthetic-private-grant")]
    public async Task InsecureAndCredentialReflectingRedirectsAreNotSent(string destination)
    {
        // Arrange
        const string token = "synthetic-private-grant";
        await using var test = Host(request =>
        {
            Assert.Equal(FeedUrl, request.RequestUri!.AbsoluteUri);
            return Redirect(destination);
        });
        var (user, feed) = await FollowAsync(test, FeedUrl, new(NewsCredentialScheme.Bearer, null, token));

        // Act
        var error = await Assert.ThrowsAsync<FeedInputException>(() => FetchAsync(user, feed));

        // Assert
        Assert.DoesNotContain(token, error.ToString());
        Assert.DoesNotContain(destination, error.ToString());
        Assert.Single(Content(test));
    }

    [Fact]
    public async Task CredentialBearingRequestUrlIsRejectedBeforeAnyNetworkCall()
    {
        // Arrange
        const string token = "synthetic-private-grant";
        await using var test = Host(_ => throw new InvalidOperationException("No request may be sent."), robots: true);
        var (user, feed) = await FollowAsync(test, FeedUrl + "?auth=" + token, new(NewsCredentialScheme.Bearer, null, token));

        // Act
        var error = await Assert.ThrowsAsync<FeedInputException>(() => FetchAsync(user, feed));

        // Assert
        Assert.DoesNotContain(token, error.ToString());
        Assert.Empty(test.Http.Requests);
    }

    [Fact]
    public async Task RedirectContainingAShortBasicPasswordIsNotFollowed()
    {
        // Arrange
        const string password = "abc123";
        await using var test = Host(request =>
        {
            Assert.Equal(FeedUrl, request.RequestUri!.AbsoluteUri);
            return Redirect("https://external.example/?key=%61bc123");
        });
        var (user, feed) = await FollowAsync(test, FeedUrl, new(NewsCredentialScheme.Basic, "fixture", password));

        // Act
        var error = await Assert.ThrowsAsync<FeedInputException>(() => FetchAsync(user, feed));

        // Assert
        Assert.Equal("The publisher reflected credential data in a redirect.", error.Message);
        Assert.DoesNotContain(password, error.ToString());
    }

    [Fact]
    public async Task ShortBasicPasswordSubstringInRawBodyDoesNotRejectResponse()
    {
        // Arrange
        await using var test = Host(_ => Ok(new StringContent("<rss><title>Story about abc1234</title></rss>")));
        var (user, feed) = await FollowAsync(test, FeedUrl, new(NewsCredentialScheme.Basic, "fixture", "abc123"));

        // Act
        var response = await FetchAsync(user, feed);

        // Assert
        Assert.NotEmpty(response.Body);
    }

    [Fact]
    public async Task ValidatorsAreOnlySentToTheirRepresentationUrl()
    {
        // Arrange
        const string origin = "https://origin.example/feed";
        const string cached = "https://cached.example/feed";
        const string moved = "https://moved.example/feed";
        var modified = new DateTimeOffset(2026, 12, 17, 9, 0, 0, TimeSpan.Zero);
        var validators = new FeedValidators(cached, "W/\"v1\"", modified);
        await using var test = Host(request =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            if (url == cached)
            {
                Assert.Equal(validators.ETag, Assert.Single(request.Headers.IfNoneMatch).ToString());
                Assert.Equal(modified, request.Headers.IfModifiedSince);
                return Redirect(moved);
            }

            Assert.Empty(request.Headers.IfNoneMatch);
            Assert.Null(request.Headers.IfModifiedSince);
            return url == origin ? Redirect(cached) : new HttpResponseMessage(HttpStatusCode.NotModified);
        });
        var (user, feed) = await FollowAsync(test, origin);

        // Act
        var error = await Assert.ThrowsAsync<FeedInputException>(() => FetchAsync(user, feed, validators));

        // Assert
        Assert.Contains("HTTP 304", error.Message);
        Assert.Equal([origin, cached, moved], Content(test));
    }

    [Fact]
    public async Task ACrossOriginRedirectChecksTheTargetsCrawlPolicyWithoutForwardingValidators()
    {
        // Arrange
        const string url = "https://article.example/story?test-token=synthetic-secret";
        var requests = new List<(string Host, string Path)>();
        await using var test = Host(request =>
        {
            var uri = request.RequestUri!;
            requests.Add((uri.Host, uri.AbsolutePath));
            Assert.Contains("TaylorOS", request.Headers.UserAgent.ToString());
            Assert.False(request.Headers.Contains("Referer"));
            if (uri.AbsolutePath == "/story")
            {
                Assert.Single(request.Headers.IfNoneMatch);
                return Redirect("https://redirect.example/private?key=private-fixture");
            }
            Assert.Empty(request.Headers.IfNoneMatch);
            return uri.Host == "redirect.example"
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("User-agent: *\nDisallow: /private\n", Encoding.UTF8, "text/plain")
                }
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        }, robots: true);
        var (user, feed) = await FollowAsync(test, url);

        // Act
        var error = await Assert.ThrowsAsync<FeedInputException>(() =>
            FetchAsync(user, feed, new FeedValidators(url, "\"private-validator\"", null)));

        // Assert
        Assert.Contains("robots.txt disallows", error.Message);
        Assert.DoesNotContain("synthetic-secret", error.Message);
        Assert.DoesNotContain("private-fixture", error.Message);
        Assert.Equal([("article.example", "/robots.txt"), ("article.example", "/story"), ("redirect.example", "/robots.txt")], requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NotModifiedKeepsSavedValidatorsTheServerOmits(bool revised)
    {
        // Arrange
        var saved = new FeedValidators(FeedUrl, "\"v1\"", new DateTimeOffset(2026, 12, 17, 9, 0, 0, TimeSpan.Zero));
        await using var test = Host(_ => revised
            ? new HttpResponseMessage(HttpStatusCode.NotModified) { Headers = { ETag = new("\"v2\"") } }
            : new HttpResponseMessage(HttpStatusCode.NotModified));
        var (user, feed) = await FollowAsync(test, FeedUrl);

        // Act
        var response = await FetchAsync(user, feed, saved);

        // Assert
        Assert.True(response.NotModified);
        Assert.Empty(response.Body);
        Assert.Equal(revised ? saved with { ETag = "\"v2\"" } : saved, response.Validators);
    }

    [Fact]
    public async Task SuccessfulResponsesReportTheirRepresentation()
    {
        // Arrange
        await using var test = Host(_ => new HttpResponseMessage(HttpStatusCode.PartialContent)
        {
            Content = new ByteArrayContent("<rss/>"u8.ToArray())
            {
                Headers = { { "Content-Type", "application/rss+xml; charset=utf-8" }, { "Last-Modified", "Thu, 17 Dec 2026 09:00:00 GMT" } }
            },
            Headers = { ETag = new("\"v3\"") }
        });
        var (user, feed) = await FollowAsync(test, FeedUrl);

        // Act
        var response = await FetchAsync(user, feed);

        // Assert
        Assert.Equal(("application/rss+xml", "utf-8", true), (response.MediaType, response.Charset, response.Partial));
        Assert.Equal(new FeedValidators(FeedUrl, "\"v3\"", new DateTimeOffset(2026, 12, 17, 9, 0, 0, TimeSpan.Zero)),
            response.Validators);
        Assert.False(response.NotModified);
    }

    [Fact]
    public async Task TransportRetainsTheHttpCharset()
    {
        // Arrange
        var latin1 = Encoding.Latin1.GetBytes(NewsSourceTestHost.RssFixture.Replace("Synthetic feed", "Café Ñews"));
        await using var test = Host(_ => Ok(new ByteArrayContent(latin1)
        {
            Headers = { { "Content-Type", "application/rss+xml; charset=iso-8859-1" } }
        }));
        var (user, feed) = await FollowAsync(test, FeedUrl);

        // Act
        var response = await FetchAsync(user, feed);

        // Assert
        Assert.Equal("iso-8859-1", response.Charset);
        Assert.Equal(latin1, response.Body);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(MaxBytes)]
    public async Task FetchReturnsAnExactLengthBodyWithOrWithoutADeclaredLength(int? contentLength)
    {
        // Arrange
        var payload = new byte[MaxBytes];
        new Random(42).NextBytes(payload);
        using var stream = new ResponseStream(payload);
        await using var test = Host(_ => Ok(new StreamContent(stream) { Headers = { ContentLength = contentLength } }));
        var (user, feed) = await FollowAsync(test, FeedUrl);

        // Act
        var body = (await FetchAsync(user, feed)).Body;

        // Assert
        Assert.Equal(payload, body);
        Assert.Equal(contentLength.HasValue, ReferenceEquals(stream.FirstReadBuffer, body));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4)]
    public async Task ABodyIsReadInFullWhenItsDeclaredLengthIsWrong(int contentLength)
    {
        // Arrange
        byte[] payload = [1, 2, 3];
        using var stream = new ResponseStream(payload);
        await using var test = Host(_ => Ok(new StreamContent(stream) { Headers = { ContentLength = contentLength } }));
        var (user, feed) = await FollowAsync(test, FeedUrl);

        // Act
        var body = (await FetchAsync(user, feed)).Body;

        // Assert
        Assert.Equal(payload, body);
    }

    [Theory]
    [InlineData(null, MaxBytes + 1)]
    [InlineData(MaxBytes, MaxBytes + 1)]
    [InlineData(MaxBytes + 1, 0)]
    public async Task FetchRejectsOversizedBodiesWithoutReadingPastTheLimitProbe(int? contentLength, int bytesRead)
    {
        // Arrange
        using var stream = new ResponseStream(new byte[MaxBytes + 2]);
        await using var test = Host(_ => Ok(new StreamContent(stream) { Headers = { ContentLength = contentLength } }));
        var (user, feed) = await FollowAsync(test, FeedUrl);

        // Act
        var error = await Assert.ThrowsAsync<FeedInputException>(() => FetchAsync(user, feed));

        // Assert
        Assert.Equal("The feed response exceeds 1 MiB.", error.Message);
        Assert.Equal(bytesRead, stream.BytesRead);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ABodyOverTheLimitIsRejectedWhetherDeclaredOrStreamed(bool declared)
    {
        // Arrange
        await using var test = Host(_ => Ok(declared
            ? new ByteArrayContent(new byte[MaxBytes + 1])
            : new StreamContent(new NonSeekableStream(MaxBytes + 1))));
        var (user, feed) = await FollowAsync(test, FeedUrl);

        // Act
        var error = await Assert.ThrowsAsync<FeedInputException>(() => FetchAsync(user, feed));

        // Assert
        Assert.Contains("exceeds 1 MiB", error.Message);
    }

    [Fact]
    public async Task AStreamedBodyAtTheLimitIsAccepted()
    {
        // Arrange
        await using var test = Host(_ => Ok(new StreamContent(new NonSeekableStream(MaxBytes))));
        var (user, feed) = await FollowAsync(test, FeedUrl);

        // Act
        var response = await FetchAsync(user, feed);

        // Assert
        Assert.Equal(MaxBytes, response.Body.Length);
    }

    [Fact]
    public async Task RedirectsAreCapped()
    {
        // Arrange
        var count = 0;
        await using var test = Host(_ => Redirect($"/{Interlocked.Increment(ref count)}"));
        var (user, feed) = await FollowAsync(test, FeedUrl);

        // Act
        var error = await Assert.ThrowsAsync<FeedInputException>(() => FetchAsync(user, feed));

        // Assert
        Assert.Contains("too many redirects", error.Message);
        Assert.Equal(4, count);
    }

    [Fact]
    public async Task RedirectRechecksDestinationBeforeSendingTheNextRequest()
    {
        // Arrange
        await using var test = Host(request => Redirect(request.RequestUri!.AbsoluteUri == FeedUrl ? "/other" : "http://169.254.169.254/"));
        var (user, feed) = await FollowAsync(test, FeedUrl);

        // Act
        var error = await Assert.ThrowsAsync<FeedInputException>(() => FetchAsync(user, feed));

        // Assert
        Assert.Contains("Destination blocked", error.Message);
        Assert.Equal([FeedUrl, "https://feeds.example/other"], Content(test));
    }

    [Fact]
    public async Task RedirectsWithoutALocationAreRejected()
    {
        // Arrange
        await using var test = Host(_ => new HttpResponseMessage(HttpStatusCode.Found));
        var (user, feed) = await FollowAsync(test, FeedUrl);

        // Act
        var error = await Assert.ThrowsAsync<FeedInputException>(() => FetchAsync(user, feed));

        // Assert
        Assert.Contains("invalid redirect", error.Message);
    }

    [Theory]
    [InlineData("https://old.example/feed", "https://new.example/feed", "https://new.example/feed")]
    [InlineData("https://temp.example/feed", "https://temp.example/feed", "https://new.example/feed")]
    // Permanent hops after a temporary one don't move the subscription away from the requested URL.
    [InlineData("https://mixed.example/feed", "https://mixed.example/feed", "https://new.example/feed")]
    public async Task PermanentRedirectTargetIdentifiesTheFeedButTemporaryRedirectsDoNot(string url, string canonical, string final)
    {
        // Arrange
        await using var test = Host(request => Redirects(request.RequestUri!));
        var (user, feed) = await FollowAsync(test, url);

        // Act
        var response = await FetchAsync(user, feed);

        // Assert
        Assert.Equal((canonical, final), (response.CanonicalUrl.AbsoluteUri, response.FinalUrl.AbsoluteUri));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, false)]
    [InlineData(HttpStatusCode.Gone, false)]
    [InlineData(HttpStatusCode.Forbidden, false)]
    [InlineData(HttpStatusCode.RequestTimeout, true)]
    [InlineData(HttpStatusCode.TooManyRequests, true)]
    [InlineData(HttpStatusCode.InternalServerError, true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    public async Task ErrorStatusesAreReportedWithWhetherARetryCanHelp(HttpStatusCode status, bool transient)
    {
        // Arrange
        await using var test = Host(_ => new HttpResponseMessage(status));
        var (user, feed) = await FollowAsync(test, FeedUrl);

        // Act
        var error = await Assert.ThrowsAsync<FeedInputException>(() => FetchAsync(user, feed));

        // Assert
        Assert.Equal(((int)status, transient), (error.Status, error.IsTransient));
        Assert.Contains($"HTTP {(int)status}", error.Message);
    }

    [Theory]
    [InlineData(false, "The feed server could not be reached or returned an invalid HTTP response.")]
    [InlineData(true, "The feed response could not be read.")]
    public async Task TransportFailuresAreTransient(bool reading, string message)
    {
        // Arrange
        await using var test = Host(_ => reading
            ? throw new IOException("Synthetic reset.")
            : throw new HttpRequestException("Synthetic connection refused."));
        var (user, feed) = await FollowAsync(test, FeedUrl);

        // Act
        var error = await Assert.ThrowsAsync<FeedInputException>(() => FetchAsync(user, feed));

        // Assert
        Assert.Equal((message, true), (error.Message, error.IsTransient));
    }

    [Fact]
    public async Task CallerCancellationIsNotReportedAsATimeout()
    {
        // Arrange
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        await using var test = Host(_ => throw new InvalidOperationException("A cancelled fetch must not send."));
        var (user, feed) = await FollowAsync(test, FeedUrl);

        // Act
        var failure = await Record.ExceptionAsync(() => FetchAsync(user, feed, ct: cancellation.Token));

        // Assert
        Assert.IsAssignableFrom<OperationCanceledException>(failure);
        Assert.Empty(test.Http.Requests);
    }

    [Fact]
    public async Task DeadlineAlsoAppliesWhileReadingTheResponseBody()
    {
        // Arrange
        using var body = new StalledStream();
        await using var test = Host(_ => Ok(new StreamContent(body)));
        var (user, feed) = await FollowAsync(test, FeedUrl);
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var fetch = FetchAsync(user, feed, ct: guard.Token);
        await body.Started.Task.WaitAsync(guard.Token);
        test.Clock.Advance(Deadline - TimeSpan.FromTicks(1));
        var completedEarly = fetch.IsCompleted;

        // Act
        test.Clock.Advance(TimeSpan.FromTicks(1));

        // Assert
        Assert.False(completedEarly);
        var exception = await Assert.ThrowsAsync<FeedInputException>(() => fetch);
        Assert.Equal(("The feed request timed out.", true), (exception.Message, exception.IsTransient));
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, false)]
    public async Task RetryAfterBlocksTheOriginUntilItsDateOrDeltaExpires(HttpStatusCode status, bool absolute)
    {
        // Arrange
        var pause = TimeSpan.FromMinutes(2);
        var calls = 0;
        NewsSourceTestHost? host = null;
        await using var test = host = Host(_ => Interlocked.Increment(ref calls) == 1 ? Paused(status) : Ok(new StringContent("<rss/>")));
        var (user, feed) = await FollowAsync(test, FeedUrl);
        var initial = await Assert.ThrowsAsync<FeedInputException>(() => FetchAsync(user, feed));
        test.Clock.Advance(pause - TimeSpan.FromTicks(1));

        // Act
        var blocked = await Assert.ThrowsAsync<FeedInputException>(() => FetchAsync(user, feed));

        // Assert
        Assert.Equal(((int)status, true), (initial.Status, initial.IsTransient));
        Assert.Contains("requested a pause", blocked.Message);
        Assert.True(blocked.IsTransient);
        Assert.Equal(1, calls);

        HttpResponseMessage Paused(HttpStatusCode code) => new(code)
        {
            Headers = { RetryAfter = absolute ? new RetryConditionHeaderValue(host!.Clock.GetUtcNow() + pause) : new(pause) }
        };
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, false)]
    public async Task AnOriginIsFetchedAgainOnceItsRetryAfterExpires(HttpStatusCode status, bool absolute)
    {
        // Arrange
        var pause = TimeSpan.FromMinutes(2);
        var calls = 0;
        NewsSourceTestHost? host = null;
        await using var test = host = Host(_ => Interlocked.Increment(ref calls) == 1 ? Paused(status) : Ok(new StringContent("<rss/>")));
        var (user, feed) = await FollowAsync(test, FeedUrl);
        await Assert.ThrowsAsync<FeedInputException>(() => FetchAsync(user, feed));
        test.Clock.Advance(pause);

        // Act
        var response = await FetchAsync(user, feed);

        // Assert
        Assert.Equal("<rss/>"u8.ToArray(), response.Body);
        Assert.Equal(2, calls);

        HttpResponseMessage Paused(HttpStatusCode code) => new(code)
        {
            Headers = { RetryAfter = absolute ? new RetryConditionHeaderValue(host!.Clock.GetUtcNow() + pause) : new(pause) }
        };
    }

    [Fact]
    public async Task ACachedRobotsPolicyIsUsedUntilItExpires()
    {
        // Arrange
        var robots = 0;
        await using var test = Host(request => RobotsThenFeed(request, ref robots), robots: true);
        var (user, feed) = await FollowAsync(test, FeedUrl);
        var first = await Assert.ThrowsAsync<FeedInputException>(() => FetchAsync(user, feed));
        test.Clock.Advance(TimeSpan.FromHours(1) - TimeSpan.FromTicks(1));

        // Act
        var cached = await Assert.ThrowsAsync<FeedInputException>(() => FetchAsync(user, feed));

        // Assert
        Assert.Contains("robots.txt disallows", first.Message);
        Assert.Equal(first.Message, cached.Message);
        Assert.Equal(1, robots);
    }

    [Fact]
    public async Task ThePublisherPolicyIsRefetchedWhenRobotsExpires()
    {
        // Arrange
        var robots = 0;
        await using var test = Host(request => RobotsThenFeed(request, ref robots), robots: true);
        var (user, feed) = await FollowAsync(test, FeedUrl);
        await Assert.ThrowsAsync<FeedInputException>(() => FetchAsync(user, feed));
        test.Clock.Advance(TimeSpan.FromHours(1));

        // Act
        var response = await FetchAsync(user, feed);

        // Assert
        Assert.Equal("<rss/>"u8.ToArray(), response.Body);
        Assert.Equal(2, robots);
    }

    [Theory]
    [InlineData("https://feeds.example/feeds/videos.xml?id=1", null, new[] { "/feeds/videos.xml?id=1" })]
    [InlineData(FeedUrl, "robots.txt disallows", new[] { "/robots.txt" })]
    [InlineData("https://feeds.example/feeds/moved", "robots.txt disallows", new[] { "/feeds/moved", "/robots.txt" })]
    public async Task ADeclaredRobotsExemptionSkipsOnlyRobotsForItsOwnAddresses(string url, string? error, string[] requests)
    {
        // Arrange
        await using var test = Host(request => request.RequestUri!.AbsolutePath switch
        {
            "/robots.txt" => Ok(new StringContent("User-agent: *\nDisallow: /")),
            "/feeds/moved" => Redirect("/other"),
            _ => Ok(new StringContent("<feed/>"))
        }, robots: true, configure: tayOs => tayOs.AddFeedRobotsExemption("https://feeds.example/feeds/"));
        var (user, feed) = await FollowAsync(test, url);

        // Act
        var outcome = await Record.ExceptionAsync(() => FetchAsync(user, feed));

        // Assert
        if (error is null)
            Assert.Null(outcome);
        else
            Assert.Contains(error, Assert.IsType<FeedInputException>(outcome).Message);
        Assert.Equal(requests, test.Http.Requests.Select(request => request.RequestUri!.PathAndQuery));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Gone)]
    public async Task MissingRobotsAllowsCrawling(HttpStatusCode robots)
    {
        // Arrange
        await using var test = Host(request => request.RequestUri!.AbsolutePath == "/robots.txt"
            ? new HttpResponseMessage(robots) { Content = new StringContent("User-agent: *\nAllow: /") }
            : Ok(new StringContent("<rss/>")), robots: true);
        var (user, feed) = await FollowAsync(test, FeedUrl);

        // Act
        var response = await FetchAsync(user, feed);

        // Assert
        Assert.Equal("<rss/>"u8.ToArray(), response.Body);
        Assert.Equal(["/robots.txt", "/feed.xml"], test.Http.Requests.Select(request => request.RequestUri!.AbsolutePath));
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "crawl policy could not be checked (HTTP 500)")]
    [InlineData(HttpStatusCode.Forbidden, "crawl policy could not be checked (HTTP 403)")]
    [InlineData(HttpStatusCode.PartialContent, "incomplete robots.txt")]
    public async Task OtherRobotsFailuresStopTheFetch(HttpStatusCode robots, string reason)
    {
        // Arrange
        await using var test = Host(request => request.RequestUri!.AbsolutePath == "/robots.txt"
            ? new HttpResponseMessage(robots) { Content = new StringContent("User-agent: *\nAllow: /") }
            : Ok(new StringContent("<rss/>")), robots: true);
        var (user, feed) = await FollowAsync(test, FeedUrl);

        // Act
        var error = await Assert.ThrowsAsync<FeedInputException>(() => FetchAsync(user, feed));

        // Assert
        Assert.Contains(reason, error.Message);
        Assert.Equal(["/robots.txt"], test.Http.Requests.Select(request => request.RequestUri!.AbsolutePath));
    }

    [Fact]
    public async Task TheNewsClientDialsThroughThePublicDestinationPolicy()
    {
        // Arrange
        // News's real network handler. localhost resolves to loopback without a network, so only the destination check
        // can stop the request; without it the connection to port 1 would be refused instead.
        await using var test = new NewsSourceTestHost((Func<HttpRequestMessage, HttpResponseMessage>?)null,
            tayOs => tayOs.AddFeatureProvider<IFeedFeatureContext, FetchProbe>(order: 10)
                .AddFeedRobotsExemption("https://localhost:1/feeds/"), rss: false, realTransport: true);
        var (user, feed) = await FollowAsync(test, "https://localhost:1/feeds/feed.xml");

        // Act
        var error = await Assert.ThrowsAsync<FeedInputException>(() => FetchAsync(user, feed));

        // Assert
        Assert.Equal(PublicDestinationPolicy.BlockedHostname, error.Message);
        Assert.Empty(test.Http.Requests);
    }

    private static NewsSourceTestHost Host(Func<HttpRequestMessage, HttpResponseMessage> respond, bool robots = false,
        Action<ITayOsBuilder>? configure = null) =>
        new(respond, tayOs =>
        {
            tayOs.AddFeatureProvider<IFeedFeatureContext, FetchProbe>(order: 10);
            configure?.Invoke(tayOs);
        }, rss: false, robots: robots);

    /// <summary>Opens an owner who follows <paramref name="url"/>, signed in to its origin with <paramref name="credential"/>.</summary>
    private static async Task<(TayOsTestHost.OpenedUser User, Guid Feed)> FollowAsync(NewsSourceTestHost test, string url,
        NewsCredentialInput? credential = null)
    {
        Guid feed = default;
        var (user, _) = await test.OpenAsync(stores =>
        {
            feed = stores.Feeds.Seed(url, "Feed", feedCredentialOrigin: credential is null ? null : Origin);
            if (credential is not null)
                stores.Credentials.Set(feed, NewsCredentialUse.Feed, Origin, stores.Feeds.CredentialRevision(feed), credential);
        });
        return (user, feed);
    }

    private static async Task<FeedResponse> FetchAsync(TayOsTestHost.OpenedUser user, Guid feed, FeedValidators? validators = null,
        CancellationToken ct = default)
    {
        var source = await user.ReadFeedAsync(feed, default) ?? throw new InvalidOperationException("The feed isn't followed.");
        var fetch = source.Features.Get<FeedFetch>() ?? throw new InvalidOperationException("The probe link didn't run.");
        return await fetch.FetchAsync(validators, ct);
    }

    private static string[] Content(NewsSourceTestHost test) => [.. test.Http.Requests
        .Where(request => request.RequestUri!.AbsolutePath != "/robots.txt")
        .Select(request => request.RequestUri!.AbsoluteUri)];

    private static HttpResponseMessage RobotsThenFeed(HttpRequestMessage request, ref int robots) =>
        Ok(new StringContent(request.RequestUri!.AbsolutePath != "/robots.txt" ? "<rss/>"
            : Interlocked.Increment(ref robots) == 1 ? "User-agent: *\nDisallow: /" : "User-agent: *\nAllow: /"));

    private static HttpResponseMessage Redirects(Uri url) => url.AbsoluteUri switch
    {
        "https://old.example/feed" => Redirect("https://moved.example/feed", HttpStatusCode.MovedPermanently),
        "https://moved.example/feed" => Redirect("https://new.example/feed", HttpStatusCode.PermanentRedirect),
        "https://temp.example/feed" => Redirect("https://new.example/feed", HttpStatusCode.Found),
        "https://mixed.example/feed" => Redirect("https://old.example/feed", HttpStatusCode.TemporaryRedirect),
        _ => Ok(new StringContent(NewsSourceTestHost.RssFixture))
    };

    private static HttpResponseMessage Ok(HttpContent content) => new(HttpStatusCode.OK) { Content = content };

    private static HttpResponseMessage Redirect(string url, HttpStatusCode status = HttpStatusCode.Redirect) => new(status)
    {
        Headers = { Location = new Uri(url, UriKind.RelativeOrAbsolute) }
    };

    /// <summary>A provider link that hands the test the fetch News bound for this source.</summary>
    private sealed class FetchProbe : IFeatureProvider<IFeedFeatureContext>
    {
        public ValueTask AddFeaturesAsync(IFeedFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            context.Host.Features.Set(new FeedFetch(context.FetchAsync));
            return next();
        }
    }

    private sealed record FeedFetch(Func<FeedValidators?, CancellationToken, Task<FeedResponse>> FetchAsync);

    private sealed class ResponseStream(byte[] payload) : MemoryStream(payload)
    {
        public override bool CanSeek => false;
        public byte[]? FirstReadBuffer { get; private set; }
        public int BytesRead { get; private set; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (FirstReadBuffer is null && MemoryMarshal.TryGetArray((ReadOnlyMemory<byte>)buffer, out var segment))
            {
                FirstReadBuffer = segment.Array;
            }

            var count = await base.ReadAsync(buffer[..Math.Min(buffer.Length, 4093)], cancellationToken);
            BytesRead += count;
            return count;
        }
    }

    private sealed class NonSeekableStream(int size) : MemoryStream(new byte[size])
    {
        public override bool CanSeek => false;
    }

    private sealed class StalledStream : MemoryStream
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override bool CanSeek => false;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }
}
