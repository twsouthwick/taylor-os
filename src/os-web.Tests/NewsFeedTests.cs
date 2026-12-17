using System.Net;
using System.Text;
using TayOs.Components.Panes.News;
using TayOs.Services.News;
using Xunit;

namespace TayOs.Tests;

public sealed class NewsFeedTests
{
    private const string Rss = """<rss version="2.0"><channel><title>Synthetic RSS</title><link>https://publisher.example/</link></channel></rss>""";
    private static readonly Uri FeedUrl = new("https://feeds.example/feed.xml");

    [Fact]
    public void ReadsRssAndAtomMetadataIncludingRelativeAlternateLinks()
    {
        Assert.Equal(new FeedMetadata("Synthetic RSS", "https://publisher.example/"), FeedXml.ReadFeed(Xml(Rss), FeedUrl));

        const string atom = """
            <feed xmlns="http://www.w3.org/2005/Atom" xml:base="/publication/">
              <title> Synthetic Atom </title>
              <link rel="self" href="atom.xml"/>
              <link href="home"/>
            </feed>
            """;
        Assert.Equal(new FeedMetadata("Synthetic Atom", "https://feeds.example/publication/home"),
            FeedXml.ReadFeed(Xml(atom), FeedUrl));
        Assert.Throws<FeedInputException>(() => FeedXml.ReadFeed(Xml("<html><title>A page</title></html>"), FeedUrl));
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("10.1.2.3")]
    [InlineData("172.31.0.1")]
    [InlineData("192.168.10.1")]
    [InlineData("169.254.169.254")]
    [InlineData("168.63.129.16")]
    [InlineData("100.100.100.200")]
    [InlineData("::1")]
    [InlineData("fe80::1")]
    [InlineData("fd00:ec2::254")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("64:ff9b::a9fe:a9fe")]
    [InlineData("2002:7f00:1::1")]
    [InlineData("::")]
    public void RejectsNonPublicAddresses(string ip) =>
        Assert.False(PublicHttpFetcher.IsPublic(IPAddress.Parse(ip)));

    [Theory]
    [InlineData("file:///fixture", "valid HTTP")]
    [InlineData("http://[", "valid HTTP")]
    [InlineData("http://./", "valid HTTP")]
    [InlineData("http://127.1/", "blocked")]
    [InlineData("http://0x7f000001/", "blocked")]
    [InlineData("http://[::ffff:127.0.0.1]/", "blocked")]
    [InlineData("https://fixture@feeds.example/", "user information")]
    public void ReportsWhyUrlIsRejected(string url, string reason) =>
        Assert.Contains(reason, Assert.Throws<FeedInputException>(() => PublicHttpFetcher.ParseUrl(url)).Message);

    [Fact]
    public async Task ConnectRechecksAddressesAndDialsTheCheckedIpRatherThanTheHost()
    {
        var host = new DnsEndPoint("feed.example", 443);
        var publicIp = IPAddress.Parse("8.8.8.8");
        var blockedIp = IPAddress.Parse("169.254.169.254");
        var queries = 0;
        var dials = new List<IPEndPoint>();
        await using var stream = new MemoryStream();
        await PublicHttpFetcher.ConnectAsync(host, Resolve, Dial, default);
        Assert.Equal(new IPEndPoint(publicIp, 443), Assert.Single(dials));

        using var sockets = PublicHttpFetcher.CreateHandler();
        sockets.ConnectCallback = (context, ct) => PublicHttpFetcher.ConnectAsync(context.DnsEndPoint, Resolve, Dial, ct);
        using var fetcher = new PublicHttpFetcher(new HttpClient(sockets));
        var exception = await Assert.ThrowsAsync<FeedInputException>(() => fetcher.FetchAsync(FeedUrl, default));
        Assert.Contains("Destination blocked", exception.Message);
        Assert.Equal(2, queries);
        Assert.Single(dials);

        ValueTask<IPAddress[]> Resolve(string _, CancellationToken ct) =>
            new(++queries == 1 ? [publicIp] : [publicIp, blockedIp]);
        ValueTask<Stream> Dial(IPEndPoint endpoint, CancellationToken ct)
        {
            dials.Add(endpoint);
            return new(stream);
        }
    }

    [Fact]
    public async Task RedirectRechecksDestinationBeforeSendingTheNextRequest()
    {
        var requests = new List<Uri>();
        using var fetcher = FakeFetcher(url =>
        {
            requests.Add(url);
            return Redirect(url == FeedUrl ? "/other" : "http://169.254.169.254/");
        });
        var exception = await Assert.ThrowsAsync<FeedInputException>(() => fetcher.FetchAsync(FeedUrl, default));
        Assert.Contains("Destination blocked", exception.Message);
        Assert.Equal([FeedUrl, new Uri(FeedUrl, "/other")], requests);
    }

    [Fact]
    public async Task CapsRedirectsAndBothDeclaredAndStreamedResponseSizes()
    {
        var count = 0;
        using var redirects = FakeFetcher(_ => Redirect($"/{++count}"));
        Assert.Contains("too many redirects",
            (await Assert.ThrowsAsync<FeedInputException>(() => redirects.FetchAsync(FeedUrl, default))).Message);
        Assert.Equal(4, count);

        using var declared = FakeFetcher(_ => Ok(new ByteArrayContent(new byte[PublicHttpFetcher.MaxBytes + 1])));
        using var streamed = FakeFetcher(_ => Ok(new StreamContent(new NonSeekableStream(PublicHttpFetcher.MaxBytes + 1))));
        using var exact = FakeFetcher(_ => Ok(new StreamContent(new NonSeekableStream(PublicHttpFetcher.MaxBytes))));
        foreach (var fetcher in new[] { declared, streamed })
        {
            Assert.Contains("exceeds 1 MiB",
                (await Assert.ThrowsAsync<FeedInputException>(() => fetcher.FetchAsync(FeedUrl, default))).Message);
        }
        Assert.Equal(PublicHttpFetcher.MaxBytes, (await exact.FetchAsync(FeedUrl, default)).Body.Length);
    }

    [Fact]
    public async Task DeadlineAlsoAppliesWhileReadingTheResponseBody()
    {
        using var fetcher = FakeFetcher(_ => Ok(new StreamContent(new StalledStream())));
        var exception = await Assert.ThrowsAsync<FeedInputException>(() =>
            fetcher.FetchAsync(FeedUrl, default).WaitAsync(TimeSpan.FromSeconds(25)));
        Assert.Contains("timed out", exception.Message);
    }

    [Fact]
    public async Task PreviewClassifiesEachEntryUsesGroupsAndDoesNotFetchCredentialUrls()
    {
        const string opml = """
            <opml version="2.0"><body>
                <outline text="Reading" type="folder">
                    <outline xmlUrl="HTTPS://NEW.example:443/feed#anchor" username="ignored"/>
                    <outline xmlUrl="https://new.example/feed"/>
                    <outline xmlUrl="https://existing.example/feed"/>
                    <outline xmlUrl="https://feeds.example/feed.xml?token=fixture-only"/>
                    <outline xmlUrl="https://fixture@feeds.example/feed.xml"/>
                    <outline xmlUrl="https://bad.example/not-feed"/>
                    <outline type="rss" text="Missing URL"/>
                </outline>
            </body></opml>
            """;
        var requests = new System.Collections.Concurrent.ConcurrentBag<string>();
        using var fetcher = FakeFetcher(url =>
        {
            requests.Add(url.Host);
            return Ok(new StringContent(url.Host == "bad.example" ? "<html/>" : Rss));
        });
        var service = new NewsSubscriptions(null!, fetcher);

        var rows = await service.PreviewRowsAsync(Xml(opml), (_, _) => Task.FromResult(
            new HashSet<string>(StringComparer.Ordinal) { "https://existing.example/feed" }), default);

        Assert.Equal([ImportDisposition.New, ImportDisposition.Duplicate, ImportDisposition.Duplicate,
            ImportDisposition.Rejected, ImportDisposition.Rejected, ImportDisposition.Rejected, ImportDisposition.Rejected],
            rows.Select(row => row.Disposition));
        Assert.All(rows, row => Assert.Equal("Reading", row.Group));
        Assert.Equal("https://new.example/feed", rows[0].Feed?.Url);
        Assert.Contains("entry 1", rows[1].Reason);
        Assert.Contains("already follow", rows[2].Reason);
        Assert.All(rows.Skip(3).Take(2), row => Assert.Null(row.Url));
        Assert.Contains("not an RSS", rows[5].Reason);
        Assert.Contains("xmlUrl", rows[6].Reason);
        Assert.Equal(["bad.example", "new.example"], requests.Order());
    }

    [Theory]
    [InlineData("""<!DOCTYPE opml><opml><body/></opml>""")]
    [InlineData("""<!DOCTYPE opml [<!ENTITY xxe SYSTEM "file:///synthetic-fixture.xml">]><opml><body>&xxe;</body></opml>""")]
    [InlineData("""<opml><body><outline xmlUrl="https://feeds.example/feed.xml"/></body></opml>junk""")]
    public async Task RejectsDtdXxeAndMalformedOpmlBeforeLookingUpAnyEntries(string xml)
    {
        await AssertInvalidOpml(Xml(xml), "not valid XML");
        Assert.Throws<FeedInputException>(() => FeedXml.ReadFeed(Xml(xml), FeedUrl));
    }

    [Fact]
    public async Task RejectsOversizedDeeplyNestedAndOverlongOpmlBeforePreviewingAnyEntries()
    {
        var outline = """<outline xmlUrl="https://feeds.example/feed.xml"/>""";
        await AssertInvalidOpml(new byte[PublicHttpFetcher.MaxBytes + 1], "exceeds 1 MiB");
        await AssertInvalidOpml(Xml($"<opml><body>{outline}{string.Concat(Enumerable.Repeat("<outline>", 31))}" +
            $"{outline}{string.Concat(Enumerable.Repeat("</outline>", 31))}</body></opml>"), "nesting");
        await AssertInvalidOpml(Xml($"<opml><body>{string.Concat(Enumerable.Repeat(outline, 101))}</body></opml>"),
            "at most 100");
    }

    private static async Task AssertInvalidOpml(byte[] document, string reason)
    {
        using var fetcher = FakeFetcher(_ => throw new InvalidOperationException("Invalid OPML must not fetch feeds."));
        var service = new NewsSubscriptions(null!, fetcher);
        var error = await Assert.ThrowsAsync<FeedInputException>(() => service.PreviewRowsAsync(document,
            (_, _) => throw new InvalidOperationException("Invalid OPML must not query subscriptions."), default));
        Assert.Contains(reason, error.Message);
    }

    private static byte[] Xml(string value) => Encoding.UTF8.GetBytes(value);

    internal static PublicHttpFetcher FakeFetcher(Func<Uri, HttpResponseMessage> respond) =>
        new(new HttpClient(new FakeHttpHandler(respond)));

    private static HttpResponseMessage Ok(HttpContent content) => new(HttpStatusCode.OK) { Content = content };

    private static HttpResponseMessage Redirect(string url) => new(HttpStatusCode.Redirect)
    {
        Headers = { Location = new Uri(url, UriKind.RelativeOrAbsolute) }
    };

    private sealed class FakeHttpHandler(Func<Uri, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request.RequestUri!));
    }

    private sealed class NonSeekableStream(int size) : MemoryStream(new byte[size])
    {
        public override bool CanSeek => false;
    }

    private sealed class StalledStream : MemoryStream
    {
        public override bool CanSeek => false;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(System.Threading.Timeout.Infinite, cancellationToken);
            return 0;
        }
    }
}
