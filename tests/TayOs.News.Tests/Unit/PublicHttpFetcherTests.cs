using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Time.Testing;
using TayOs.Services.News;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class PublicHttpFetcherTests
{
    private static readonly Uri FeedUrl = new("https://feeds.example/feed.xml");

    [Theory]
    [InlineData(NewsCredentialScheme.Basic, "Basic", "Zml4dHVyZTpzeW50aGV0aWMtcHJpdmF0ZS1ncmFudA==")]
    [InlineData(NewsCredentialScheme.Bearer, "Bearer", "synthetic-private-grant")]
    public async Task CredentialStaysOnTheOriginalHttpsOriginAndNeverReattaches(NewsCredentialScheme scheme,
        string schemeName, string parameter)
    {
        var credential = new NewsRequestCredential("https://feeds.example",
            new(scheme, "fixture", "synthetic-private-grant"));
        var contentRequests = new List<string>();
        using var fetcher = NewsFeedTests.FakeFetcher((request, _) =>
        {
            var url = request.RequestUri!;
            if (url.AbsolutePath == "/robots.txt")
            {
                Assert.Null(request.Headers.Authorization);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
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
            return Task.FromResult(next is not null
                ? new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new Uri(next, UriKind.RelativeOrAbsolute) } }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<rss/>") });
        }, serveRobots: true);

        var response = await fetcher.FetchAsync(FeedUrl, default, credential: credential);

        Assert.Equal(4, contentRequests.Count);
        Assert.Equal("https://feeds.example/final", response.FinalUrl.AbsoluteUri);
    }

    [Theory]
    [InlineData("http://feeds.example/insecure")]
    [InlineData("https://external.example/synthetic-private-grant")]
    public async Task InsecureAndCredentialReflectingRedirectsAreNotSent(string destination)
    {
        const string token = "synthetic-private-grant";
        var credential = new NewsRequestCredential("https://feeds.example", new(NewsCredentialScheme.Bearer, null, token));
        using var fetcher = NewsFeedTests.FakeFetcher(url =>
        {
            Assert.Equal(FeedUrl, url);
            return new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new Uri(destination) } };
        });

        var error = await Assert.ThrowsAsync<FeedInputException>(() => fetcher.FetchAsync(FeedUrl, default, credential: credential));

        Assert.DoesNotContain(token, error.ToString());
        Assert.DoesNotContain(destination, error.ToString());
    }

    [Fact]
    public async Task CredentialBearingRequestUrlIsRejectedBeforeAnyNetworkCall()
    {
        const string token = "synthetic-private-grant";
        var credential = new NewsRequestCredential("https://feeds.example", new(NewsCredentialScheme.Bearer, null, token));
        using var fetcher = NewsFeedTests.FakeFetcher((_, _) =>
            throw new InvalidOperationException("No request may be sent."), serveRobots: true);

        var error = await Assert.ThrowsAsync<FeedInputException>(() =>
            fetcher.FetchAsync(new Uri(FeedUrl, "?auth=" + token), default, credential: credential));

        Assert.DoesNotContain(token, error.ToString());
    }

    [Fact]
    public async Task RedirectContainingAShortBasicPasswordIsNotFollowed()
    {
        const string password = "abc123";
        var credential = new NewsRequestCredential("https://feeds.example", new(NewsCredentialScheme.Basic, "fixture", password));
        using var fetcher = NewsFeedTests.FakeFetcher(url =>
        {
            Assert.Equal(FeedUrl, url);
            return new HttpResponseMessage(HttpStatusCode.Redirect)
            {
                Headers = { Location = new Uri("https://external.example/?key=%61bc123") }
            };
        });

        var error = await Assert.ThrowsAsync<FeedInputException>(() => fetcher.FetchAsync(FeedUrl, default, credential: credential));

        Assert.Equal("The publisher reflected credential data in a redirect.", error.Message);
        Assert.DoesNotContain(password, error.ToString());
    }

    [Fact]
    public async Task ShortBasicPasswordSubstringInRawBodyDoesNotRejectResponse()
    {
        var credential = new NewsRequestCredential("https://feeds.example", new(NewsCredentialScheme.Basic, "fixture", "abc123"));
        using var fetcher = NewsFeedTests.FakeFetcher(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("<rss><title>Story about abc1234</title></rss>")
        });

        Assert.NotEmpty((await fetcher.FetchAsync(FeedUrl, default, credential: credential)).Body);
    }

    [Fact]
    public async Task NotModifiedKeepsSavedValidatorsTheServerOmits()
    {
        var modified = new DateTimeOffset(2026, 12, 17, 9, 0, 0, TimeSpan.Zero);
        var saved = new FeedValidators(FeedUrl.AbsoluteUri, "\"v1\"", modified);
        using var unchanged = NewsFeedTests.FakeFetcher(_ => new HttpResponseMessage(HttpStatusCode.NotModified));
        using var revised = NewsFeedTests.FakeFetcher(_ => new HttpResponseMessage(HttpStatusCode.NotModified)
        {
            Headers = { ETag = new("\"v2\"") }
        });

        var response = await unchanged.FetchAsync(FeedUrl, default, saved);
        Assert.True(response.NotModified);
        Assert.Empty(response.Body);
        Assert.Equal(saved, response.Validators);

        Assert.Equal(saved with { ETag = "\"v2\"" }, (await revised.FetchAsync(FeedUrl, default, saved)).Validators);
    }

    [Fact]
    public async Task SuccessfulResponsesReportTheirRepresentation()
    {
        using var fetcher = NewsFeedTests.FakeFetcher(_ => new HttpResponseMessage(HttpStatusCode.PartialContent)
        {
            Content = new ByteArrayContent("<rss/>"u8.ToArray())
            {
                Headers = { { "Content-Type", "application/rss+xml; charset=utf-8" }, { "Last-Modified", "Thu, 17 Dec 2026 09:00:00 GMT" } }
            },
            Headers = { ETag = new("\"v3\"") }
        });

        var response = await fetcher.FetchAsync(FeedUrl, default);

        Assert.Equal(("application/rss+xml", "utf-8", true), (response.MediaType, response.Charset, response.Partial));
        Assert.Equal(new FeedValidators(FeedUrl.AbsoluteUri, "\"v3\"", new DateTimeOffset(2026, 12, 17, 9, 0, 0, TimeSpan.Zero)),
            response.Validators);
        Assert.False(response.NotModified);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(PublicHttpFetcher.MaxBytes)]
    public async Task FetchReturnsAnExactLengthBodyWithOrWithoutADeclaredLength(int? contentLength)
    {
        var payload = new byte[PublicHttpFetcher.MaxBytes];
        new Random(42).NextBytes(payload);
        using var stream = new ResponseStream(payload);
        var content = new StreamContent(stream) { Headers = { ContentLength = contentLength } };
        using var fetcher = NewsFeedTests.FakeFetcher(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = content });

        var body = (await fetcher.FetchAsync(FeedUrl, default)).Body;

        Assert.Equal(payload, body);
        if (contentLength.HasValue)
        {
            Assert.Same(stream.FirstReadBuffer, body);
        }
        else
        {
            Assert.NotSame(stream.FirstReadBuffer, body);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4)]
    public async Task BoundedReadReturnsOnlyTheBytesReadWhenTheDeclaredLengthDiffers(int contentLength)
    {
        byte[] payload = [1, 2, 3];
        using var stream = new ResponseStream(payload);

        var body = await PublicHttpFetcher.ReadBoundedAsync(stream, "too large", default, maxBytes: 4, contentLength: contentLength);

        Assert.Equal(payload, body);
    }

    [Theory]
    [InlineData(null, PublicHttpFetcher.MaxBytes + 1)]
    [InlineData(PublicHttpFetcher.MaxBytes, PublicHttpFetcher.MaxBytes + 1)]
    [InlineData(PublicHttpFetcher.MaxBytes + 1, 0)]
    public async Task FetchRejectsOversizedBodiesWithoutReadingPastTheLimitProbe(int? contentLength, int bytesRead)
    {
        using var stream = new ResponseStream(new byte[PublicHttpFetcher.MaxBytes + 2]);
        var content = new StreamContent(stream) { Headers = { ContentLength = contentLength } };
        using var fetcher = NewsFeedTests.FakeFetcher(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = content });

        var error = await Assert.ThrowsAsync<FeedInputException>(() => fetcher.FetchAsync(FeedUrl, default));

        Assert.Equal("The feed response exceeds 1 MiB.", error.Message);
        Assert.Equal(bytesRead, stream.BytesRead);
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
        using var fetcher = NewsFeedTests.FakeFetcher(_ => new HttpResponseMessage(status));

        var error = await Assert.ThrowsAsync<FeedInputException>(() => fetcher.FetchAsync(FeedUrl, default));

        Assert.Equal(((int)status, transient), (error.Status, error.IsTransient));
        Assert.Contains($"HTTP {(int)status}", error.Message);
    }

    [Fact]
    public async Task TransportFailuresAreTransient()
    {
        using var unreachable = NewsFeedTests.FakeFetcher(_ => throw new HttpRequestException("Synthetic connection refused."));
        using var unreadable = NewsFeedTests.FakeFetcher(_ => throw new IOException("Synthetic reset."));

        var reach = await Assert.ThrowsAsync<FeedInputException>(() => unreachable.FetchAsync(FeedUrl, default));
        var read = await Assert.ThrowsAsync<FeedInputException>(() => unreadable.FetchAsync(FeedUrl, default));

        Assert.Equal(("The feed server could not be reached or returned an invalid HTTP response.", true), (reach.Message, reach.IsTransient));
        Assert.Equal(("The feed response could not be read.", true), (read.Message, read.IsTransient));
    }

    [Fact]
    public async Task CallerCancellationIsNotReportedAsATimeout()
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        using var fetcher = NewsFeedTests.FakeFetcher(_ => throw new InvalidOperationException("A cancelled fetch must not send."));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fetcher.FetchAsync(FeedUrl, cancellation.Token));
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, false)]
    public async Task RetryAfterBlocksTheOriginUntilItsDateOrDeltaExpires(HttpStatusCode status, bool absolute)
    {
        var time = new FakeTimeProvider();
        var pause = TimeSpan.FromMinutes(2);
        var retryAfter = absolute ? new RetryConditionHeaderValue(time.GetUtcNow() + pause) : new(pause);
        var calls = 0;
        using var fetcher = NewsFeedTests.FakeFetcher(_ => ++calls == 1
            ? new HttpResponseMessage(status) { Headers = { RetryAfter = retryAfter } }
            : new HttpResponseMessage(HttpStatusCode.OK), time);

        var initial = await Assert.ThrowsAsync<FeedInputException>(() => fetcher.FetchAsync(FeedUrl, default));
        Assert.Equal((int)status, initial.Status);
        Assert.True(initial.IsTransient);

        var tick = TimeSpan.FromTicks(1);
        time.Advance(pause - tick);
        var blocked = await Assert.ThrowsAsync<FeedInputException>(() => fetcher.FetchAsync(FeedUrl, default));
        Assert.Contains("requested a pause", blocked.Message);
        Assert.True(blocked.IsTransient);
        Assert.Equal(1, calls);

        time.Advance(tick);
        await fetcher.FetchAsync(FeedUrl, default);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task ThePublisherPolicyIsRefetchedWhenRobotsExpires()
    {
        var time = new FakeTimeProvider();
        var robots = 0;
        using var fetcher = NewsFeedTests.FakeFetcher((request, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(request.RequestUri!.AbsolutePath != "/robots.txt" ? "<rss/>"
                    : ++robots == 1 ? "User-agent: *\nDisallow: /" : "User-agent: *\nAllow: /")
            }), serveRobots: true, timeProvider: time);

        var first = await Assert.ThrowsAsync<FeedInputException>(() => fetcher.FetchAsync(FeedUrl, default));
        Assert.Contains("robots.txt disallows", first.Message);

        var tick = TimeSpan.FromTicks(1);
        time.Advance(TimeSpan.FromHours(1) - tick);
        var cached = await Assert.ThrowsAsync<FeedInputException>(() => fetcher.FetchAsync(FeedUrl, default));
        Assert.Equal(first.Message, cached.Message);
        Assert.Equal(1, robots);

        time.Advance(tick);
        Assert.Equal("<rss/>"u8.ToArray(), (await fetcher.FetchAsync(FeedUrl, default)).Body);
        Assert.Equal(2, robots);
    }

    [Fact]
    public async Task ADeclaredRobotsExemptionSkipsOnlyRobotsForItsOwnAddresses()
    {
        var requests = new List<string>();
        using var fetcher = NewsFeedTests.FakeFetcher((request, _) =>
        {
            var url = request.RequestUri!;
            requests.Add(url.PathAndQuery);
            return Task.FromResult(url.AbsolutePath switch
            {
                "/robots.txt" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("User-agent: *\nDisallow: /") },
                "/feeds/moved" => new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri("/other", UriKind.Relative) } },
                _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<feed/>") }
            });
        }, serveRobots: true, robotsExemptions: [new FeedRobotsExemption(new Uri("https://feeds.example/feeds/"))]);

        Assert.Equal("<feed/>"u8.ToArray(), (await fetcher.FetchAsync(new Uri("https://feeds.example/feeds/videos.xml?id=1"), default)).Body);
        Assert.Equal(["/feeds/videos.xml?id=1"], requests);

        Assert.Contains("robots.txt disallows",
            (await Assert.ThrowsAsync<FeedInputException>(() => fetcher.FetchAsync(FeedUrl, default))).Message);
        Assert.Contains("robots.txt disallows", (await Assert.ThrowsAsync<FeedInputException>(() =>
            fetcher.FetchAsync(new Uri("https://feeds.example/feeds/moved"), default))).Message);
        Assert.Equal(["/feeds/videos.xml?id=1", "/robots.txt", "/feeds/moved"], requests);
    }

    [Theory]
    [InlineData("https://www.youtube.com/feeds/videos.xml?channel_id=UC1", true)]
    [InlineData("https://WWW.YouTube.com/feeds/videos.xml?playlist_id=PL1", true)]
    [InlineData("https://www.youtube.com/feeds/videos.xml/extra", false)]
    [InlineData("https://www.youtube.com/feeds/videos.xmlx", false)]
    [InlineData("http://www.youtube.com/feeds/videos.xml", false)]
    [InlineData("https://www.youtube.com:8443/feeds/videos.xml", false)]
    [InlineData("https://youtube.com/feeds/videos.xml", false)]
    [InlineData("https://www.youtube.com.evil.example/feeds/videos.xml", false)]
    [InlineData("https://user@www.youtube.com/feeds/videos.xml", false)]
    public void AnExactPathExemptionMatchesOnlyThatPathOnItsOrigin(string url, bool matches) =>
        Assert.Equal(matches, new FeedRobotsExemption(new Uri("https://www.youtube.com/feeds/videos.xml")).Matches(new Uri(url)));

    [Theory]
    [InlineData("http://feeds.example/feeds/")]
    [InlineData("https://feeds.example/")]
    [InlineData("https://feeds.example/feeds?x=1")]
    [InlineData("https://user@feeds.example/feeds/")]
    public void RobotsExemptionsNeedAnHttpsPathPrefix(string prefix) =>
        Assert.Throws<ArgumentException>(() => new FeedRobotsExemption(new Uri(prefix)));

    [Fact]
    public async Task RedirectsWithoutALocationAreRejected()
    {
        using var fetcher = NewsFeedTests.FakeFetcher(_ => new HttpResponseMessage(HttpStatusCode.Found));

        Assert.Contains("invalid redirect",
            (await Assert.ThrowsAsync<FeedInputException>(() => fetcher.FetchAsync(FeedUrl, default))).Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, null)]
    [InlineData(HttpStatusCode.Gone, null)]
    [InlineData(HttpStatusCode.InternalServerError, "crawl policy could not be checked (HTTP 500)")]
    [InlineData(HttpStatusCode.Forbidden, "crawl policy could not be checked (HTTP 403)")]
    [InlineData(HttpStatusCode.PartialContent, "incomplete robots.txt")]
    public async Task MissingRobotsAllowsCrawlingButOtherRobotsFailuresStopTheFetch(HttpStatusCode robots, string? reason)
    {
        var requests = new List<string>();
        using var fetcher = NewsFeedTests.FakeFetcher((request, _) =>
        {
            requests.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(request.RequestUri.AbsolutePath == "/robots.txt"
                ? new HttpResponseMessage(robots) { Content = new StringContent("User-agent: *\nAllow: /") }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<rss/>") });
        }, serveRobots: true);

        if (reason is null)
        {
            Assert.Equal("<rss/>"u8.ToArray(), (await fetcher.FetchAsync(FeedUrl, default)).Body);
            Assert.Equal(["/robots.txt", FeedUrl.AbsolutePath], requests);
        }
        else
        {
            Assert.Contains(reason, (await Assert.ThrowsAsync<FeedInputException>(() => fetcher.FetchAsync(FeedUrl, default))).Message);
            Assert.Equal(["/robots.txt"], requests);
        }
    }

    [Fact]
    public async Task BoundedReadsAcceptTheLimitAndRejectOneByteMore()
    {
        Assert.Equal(4, (await PublicHttpFetcher.ReadBoundedAsync(new MemoryStream(new byte[4]), "too large", default, maxBytes: 4)).Length);
        Assert.Equal("too large", (await Assert.ThrowsAsync<FeedInputException>(() =>
            PublicHttpFetcher.ReadBoundedAsync(new MemoryStream(new byte[5]), "too large", default, maxBytes: 4))).Message);
    }

    [Fact]
    public async Task ConnectTriesEachCheckedAddressAndSkipsDnsForLiterals()
    {
        var dials = new List<IPEndPoint>();
        await using var stream = new MemoryStream();
        IPAddress[] addresses = [IPAddress.Parse("8.8.8.8"), IPAddress.Parse("8.8.4.4")];

        Assert.Same(stream, await PublicHttpFetcher.ConnectAsync(new DnsEndPoint("feed.example", 443),
            (_, _) => new(addresses), (endpoint, _) => Dial(endpoint, failFirst: true), default));
        Assert.Equal([new IPEndPoint(addresses[0], 443), new IPEndPoint(addresses[1], 443)], dials);

        dials.Clear();
        await PublicHttpFetcher.ConnectAsync(new DnsEndPoint("1.1.1.1", 80),
            (_, _) => throw new InvalidOperationException("Literal addresses must not be resolved."),
            (endpoint, _) => Dial(endpoint, failFirst: false), default);
        Assert.Equal([new IPEndPoint(IPAddress.Parse("1.1.1.1"), 80)], dials);

        await Assert.ThrowsAsync<SocketException>(async () => await PublicHttpFetcher.ConnectAsync(
            new DnsEndPoint("feed.example", 443), (_, _) => new(addresses),
            (_, _) => throw new SocketException((int)SocketError.ConnectionRefused), default));

        ValueTask<Stream> Dial(IPEndPoint endpoint, bool failFirst)
        {
            dials.Add(endpoint);
            return failFirst && dials.Count == 1
                ? throw new SocketException((int)SocketError.ConnectionRefused)
                : new ValueTask<Stream>(stream);
        }
    }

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
}
