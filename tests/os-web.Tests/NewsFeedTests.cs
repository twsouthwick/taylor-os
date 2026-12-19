using System.Net;
using System.Text;
using Microsoft.Extensions.Time.Testing;
using TayOs.Components.Panes.News;
using TayOs.Services.News;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class NewsFeedTests
{
    private const string Rss = """<rss version="2.0"><channel><title>Synthetic RSS</title><link>https://publisher.example/</link><description>Fixture</description></channel></rss>""";
    private static readonly Uri FeedUrl = new("https://feeds.example/feed.xml");

    [Fact]
    public void ReadsRssAndAtomMetadataIncludingRelativeAlternateLinks()
    {
        // Neither fixture has items or entries: an empty but well-described feed is valid.
        Assert.Equal(new FeedMetadata("Synthetic RSS", "https://publisher.example/"), FeedXml.ReadFeed(Xml(Rss), FeedUrl));

        const string atom = """
            <feed xmlns="http://www.w3.org/2005/Atom" xml:base="/publication/">
              <title> Synthetic Atom </title>
              <id>urn:uuid:00000000-0000-0000-0000-000000000001</id>
              <updated>2026-12-17T09:00:00Z</updated>
              <link rel="self" href="atom.xml"/>
              <link href="home"/>
            </feed>
            """;
        Assert.Equal(new FeedMetadata("Synthetic Atom", "https://feeds.example/publication/home"),
            FeedXml.ReadFeed(Xml(atom), FeedUrl));
        Assert.Throws<FeedInputException>(() => FeedXml.ReadFeed(Xml("<html><title>A page</title></html>"), FeedUrl));
    }

    [Fact]
    public void AtomUsesThePublisherIdNotTheLinkOrTitleForEntryIdentity()
    {
        const string atom = """
            <feed xmlns="http://www.w3.org/2005/Atom" xml:base="/publication/">
              <title>Atom fixture</title><id>urn:synthetic:feed</id><updated>2026-12-17T09:00:00Z</updated>
              <entry xml:base="articles/">
                <id>urn:synthetic:item</id><title>Headline</title><link href="one"/><summary>Excerpt</summary>
                <published>2026-12-17T02:00:00-07:00</published>
              </entry>
              <entry><id>urn:synthetic:item</id><title>Duplicate</title></entry>
            </feed>
            """;

        var original = Assert.Single(FeedXml.ReadItems(Xml(atom), FeedUrl, null));
        var revisedXml = atom.Replace("Headline", "Revised headline").Replace("href=\"one\"", "href=\"two\"");
        var revised = Assert.Single(FeedXml.ReadItems(Xml(revisedXml), FeedUrl, null));
        Assert.Equal("https://feeds.example/publication/articles/one", original.Url);
        Assert.Equal(new DateTimeOffset(2026, 12, 17, 9, 0, 0, TimeSpan.Zero), original.PublishedAtUtc);
        Assert.Equal(original.Key, revised.Key);
        Assert.NotEqual(original.ContentHash(), revised.ContentHash());
    }

    [Fact]
    public void HtmlExcerptsBecomePlainTextBeforeTruncation()
    {
        var longParagraph = string.Concat(Enumerable.Repeat("<p><strong>word</strong> </p>", 300));
        var rss = $$"""
            <rss version="2.0"><channel><title>T</title><link>https://p.example/</link><description>D</description>
              <item><guid>1</guid><description><![CDATA[<p>Fish &amp; <b>chips</b></p><script>alert(1)</script>&lt;not a tag&gt;]]></description></item>
              <item><guid>2</guid><description><![CDATA[{{longParagraph}}]]></description></item>
            </channel></rss>
            """;
        const string atom = """
            <feed xmlns="http://www.w3.org/2005/Atom"><title>T</title><id>urn:f</id><updated>2026-12-17T09:00:00Z</updated>
              <entry><id>urn:html</id><title>H</title><summary type="html">&lt;em&gt;Caf&amp;eacute;&lt;/em&gt; news</summary></entry>
              <entry><id>urn:text</id><title>T</title><summary type="text">Literal &lt;b&gt; text</summary></entry>
            </feed>
            """;

        var excerpts = FeedXml.ReadItems(Xml(rss), FeedUrl, null).Select(item => item.Excerpt).ToArray();
        Assert.Equal("Fish & chips <not a tag>", excerpts[0]);
        Assert.Equal(1024, excerpts[1]!.Length);
        Assert.StartsWith("word word", excerpts[1]);
        Assert.Equal(new[] { "Café news", "Literal <b> text" },
            FeedXml.ReadItems(Xml(atom), FeedUrl, null).Select(item => item.Excerpt));
    }

    [Fact]
    public void ArticleLinksKeepFragmentsSoGuidlessItemsOnOnePageStayDistinct()
    {
        const string rss = """
            <rss version="2.0"><channel><title>T</title><link>https://p.example/#home</link><description>D</description>
              <item><title>One</title><link>/page#one</link></item>
              <item><title>Two</title><link>/page#two</link></item>
              <item><guid>id</guid><title>Three</title><link>https://p.example/page#three</link></item>
            </channel></rss>
            """;

        var items = FeedXml.ReadItems(Xml(rss), FeedUrl, null);
        Assert.Equal(new[] { "https://feeds.example/page#one", "https://feeds.example/page#two", "https://p.example/page#three" },
            items.Select(item => item.Url));
        Assert.Equal(3, items.Select(item => item.Key).Distinct().Count());
        // Site links and fetch URLs keep their fragment-free canonical form.
        Assert.Equal("https://p.example/", FeedXml.ReadFeed(Xml(rss), FeedUrl).SiteUrl);
        Assert.Equal("https://p.example/feed", PublicHttpFetcher.ParseUrl("https://p.example/feed#x").AbsoluteUri);
    }

    [Fact]
    public async Task ValidatorsAreOnlySentToTheirRepresentationUrl()
    {
        var origin = new Uri("https://origin.example/feed");
        var cached = new Uri("https://cached.example/feed");
        var moved = new Uri("https://moved.example/feed");
        var modified = new DateTimeOffset(2026, 12, 17, 9, 0, 0, TimeSpan.Zero);
        var validators = new FeedValidators(cached.AbsoluteUri, "W/\"v1\"", modified);
        var requests = new List<Uri>();
        using var fetcher = FakeFetcher((request, _) =>
        {
            var url = request.RequestUri!;
            requests.Add(url);
            if (url == cached)
            {
                Assert.Equal(validators.ETag, Assert.Single(request.Headers.IfNoneMatch).ToString());
                Assert.Equal(modified, request.Headers.IfModifiedSince);
                return Task.FromResult(Redirect(moved.AbsoluteUri));
            }

            Assert.Empty(request.Headers.IfNoneMatch);
            Assert.Null(request.Headers.IfModifiedSince);
            return Task.FromResult(url == origin
                ? Redirect(cached.AbsoluteUri)
                : new HttpResponseMessage(HttpStatusCode.NotModified));
        });

        var error = await Assert.ThrowsAsync<FeedInputException>(() => fetcher.FetchAsync(origin, default, validators));
        Assert.Contains("HTTP 304", error.Message);
        Assert.Equal(new[] { origin, cached, moved }, requests);
    }

    [Theory]
    [InlineData("""<rss version="2.0"><channel><link>https://p.example/</link><description/></channel></rss>""", "RSS channel is missing its title")]
    [InlineData("""<rss version="2.0"><channel><title> </title><link>https://p.example/</link><description/></channel></rss>""", "RSS channel is missing its title")]
    [InlineData("""<rss version="2.0"><channel><title>T</title><description/></channel></rss>""", "RSS channel is missing its link")]
    [InlineData("""<rss version="2.0"><channel><title>T</title><link>https://p.example/</link></channel></rss>""", "RSS channel is missing its description")]
    [InlineData("""<feed xmlns="http://www.w3.org/2005/Atom"><id>urn:x</id><updated>2026-12-17T09:00:00Z</updated></feed>""", "Atom feed is missing its title")]
    [InlineData("""<feed xmlns="http://www.w3.org/2005/Atom"><title>T</title><updated>2026-12-17T09:00:00Z</updated></feed>""", "Atom feed is missing its id")]
    [InlineData("""<feed xmlns="http://www.w3.org/2005/Atom"><title>T</title><id>urn:x</id></feed>""", "Atom feed is missing its updated time")]
    [InlineData("""<feed xmlns="http://www.w3.org/2005/Atom"><title>T</title><id>urn:x</id><updated>yesterday</updated></feed>""", "invalid updated time")]
    public void RejectsFeedsMissingRequiredFeedLevelMetadata(string xml, string reason) =>
        Assert.Contains(reason, Assert.Throws<FeedInputException>(() => FeedXml.ReadFeed(Xml(xml), FeedUrl)).Message);

    [Fact]
    public async Task UsesTheHttpCharsetWhenTheBodyHasNoByteOrderMark()
    {
        var latin1 = Encoding.Latin1.GetBytes(Rss.Replace("Synthetic RSS", "Café Ñews"));
        using var fetcher = FakeFetcher(_ => Ok(Content(latin1, "application/rss+xml; charset=iso-8859-1")));
        var response = await fetcher.FetchAsync(FeedUrl, default);

        Assert.Equal("iso-8859-1", response.Charset);
        Assert.Equal("Café Ñews", FeedXml.ReadFeed(response.Body, response.FinalUrl, response.Charset).Title);
        // Read as the default UTF-8, the same bytes are not well-formed.
        Assert.Throws<FeedInputException>(() => FeedXml.ReadFeed(response.Body, FeedUrl));

        // A byte order mark takes precedence over a conflicting HTTP charset.
        var utf8WithBom = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(Rss.Replace("Synthetic RSS", "Café"))).ToArray();
        Assert.Equal("Café", FeedXml.ReadFeed(utf8WithBom, FeedUrl, "iso-8859-1").Title);

        Assert.Contains("unsupported character set",
            Assert.Throws<FeedInputException>(() => FeedXml.ReadFeed(Xml(Rss), FeedUrl, "x-not-a-charset")).Message);
        Assert.Contains("declared character set",
            Assert.Throws<FeedInputException>(() => FeedXml.ReadFeed(latin1, FeedUrl, "utf-8")).Message);
    }

    [Theory]
    [InlineData("gzip")]
    [InlineData("deflate")]
    [InlineData("br")]
    public async Task CorruptCompressedBodyBecomesARejectedRowWithoutAbortingThePreview(string encoding)
    {
        var garbage = Enumerable.Range(0, 512).Select(i => (byte)(i * 37 + 11)).ToArray();
        using var fetcher = FakeFetcher(url => url.Host == "corrupt.example"
            ? Ok(new StreamContent(Decompressing(encoding, garbage)))
            : Ok(new StringContent(Rss)));
        var service = new NewsSubscriptions(null!, fetcher, null!, TestUsers.User(Guid.NewGuid()));
        const string opml = """
            <opml version="2.0"><body>
                <outline xmlUrl="https://corrupt.example/feed"/>
                <outline xmlUrl="https://healthy.example/feed"/>
            </body></opml>
            """;

        var rows = await service.PreviewRowsAsync(Xml(opml), (_, _) => Task.FromResult(new HashSet<string>()), default);

        Assert.Equal([ImportDisposition.Rejected, ImportDisposition.New], rows.Select(row => row.Disposition));
        Assert.Contains("could not be decompressed", rows[0].Reason);
    }

    [Fact]
    public async Task PermanentRedirectTargetIdentifiesTheFeedButTemporaryRedirectsDoNot()
    {
        using var fetcher = FakeFetcher(url => url.AbsoluteUri switch
        {
            "https://old.example/feed" => Redirect(HttpStatusCode.MovedPermanently, "https://moved.example/feed"),
            "https://moved.example/feed" => Redirect(HttpStatusCode.PermanentRedirect, "https://new.example/feed"),
            "https://temp.example/feed" => Redirect(HttpStatusCode.Found, "https://new.example/feed"),
            "https://mixed.example/feed" => Redirect(HttpStatusCode.TemporaryRedirect, "https://old.example/feed"),
            _ => Ok(new StringContent(Rss))
        });

        Assert.Equal("https://new.example/feed", (await fetcher.FetchAsync(new Uri("https://old.example/feed"), default)).CanonicalUrl.AbsoluteUri);
        var temporary = await fetcher.FetchAsync(new Uri("https://temp.example/feed"), default);
        Assert.Equal(("https://temp.example/feed", "https://new.example/feed"),
            (temporary.CanonicalUrl.AbsoluteUri, temporary.FinalUrl.AbsoluteUri));
        // Permanent hops after a temporary one don't move the subscription away from the requested URL.
        Assert.Equal("https://mixed.example/feed", (await fetcher.FetchAsync(new Uri("https://mixed.example/feed"), default)).CanonicalUrl.AbsoluteUri);

        var owner = Guid.NewGuid();
        var service = new NewsSubscriptions(null!, fetcher, null!, TestUsers.User(owner));
        const string opml = """
            <opml version="2.0"><body>
                <outline xmlUrl="https://old.example/feed"/>
                <outline xmlUrl="https://new.example/feed"/>
                <outline xmlUrl="https://temp.example/feed"/>
            </body></opml>
            """;
        var rows = await service.PreviewRowsAsync(Xml(opml), (_, _) => Task.FromResult(new HashSet<string>()), default);
        Assert.Equal([ImportDisposition.New, ImportDisposition.Duplicate, ImportDisposition.New], rows.Select(row => row.Disposition));
        Assert.Equal("https://new.example/feed", rows[0].Feed?.Url);
        Assert.Contains("entry 1", rows[1].Reason);
        Assert.Equal("https://temp.example/feed", rows[2].Feed?.Url);

        var queried = new List<string[]>();
        rows = await service.PreviewRowsAsync(Xml(opml), (urls, _) =>
        {
            queried.Add(urls);
            return Task.FromResult(urls.Contains("https://new.example/feed")
                ? new HashSet<string>(StringComparer.Ordinal) { "https://new.example/feed" }
                : new HashSet<string>());
        }, default);
        Assert.Equal([ImportDisposition.Duplicate, ImportDisposition.Duplicate, ImportDisposition.New], rows.Select(row => row.Disposition));
        Assert.Contains("permanently redirects", rows[0].Reason);
        Assert.Single(queried);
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
        using var fetcher = new PublicHttpFetcher(new HttpClient(sockets), TimeProvider.System);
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
    public async Task InternalFeedDialsPinnedAddressOnlyForTheConfiguredOwnerAndExactSubscriptionUrl()
    {
        var owner = Guid.NewGuid();
        var url = new Uri("http://fixture.lan:8080/rss");
        var sibling = new Uri(url, "/other");
        var requests = new List<string>();
        var dials = new List<IPEndPoint>();
        using var feeds = new InternalFeeds(InternalFeed(owner, url.AbsoluteUri, "192.168.10.20"), (endpoint, _) =>
        {
            dials.Add(endpoint);
            return new(new FeedWireStream($"200 OK\r\nContent-Length: {Encoding.UTF8.GetByteCount(Rss)}\r\n\r\n{Rss}", requests));
        });
        using var publicHandler = PublicHttpFetcher.CreateHandler();
        publicHandler.ConnectCallback = (context, ct) => PublicHttpFetcher.ConnectAsync(context.DnsEndPoint,
            (_, _) => new([IPAddress.Parse("192.168.10.20")]),
            (_, _) => throw new InvalidOperationException("The public transport must not dial the private address."), ct);
        using var fetcher = new PublicHttpFetcher(new HttpClient(publicHandler), TimeProvider.System, TimeSpan.Zero, feeds);
        var subscriptions = new NewsSubscriptions(null!, fetcher, null!, TestUsers.User(owner));

        var rows = await subscriptions.PreviewRowsAsync(Xml($"""<opml version="2.0"><body><outline xmlUrl="{url}"/></body></opml>"""),
            (_, _) => Task.FromResult(new HashSet<string>()), default);
        Assert.Equal(ImportDisposition.New, Assert.Single(rows).Disposition);
        Assert.Equal(new IPEndPoint(IPAddress.Parse("192.168.10.20"), 8080), Assert.Single(dials));
        Assert.StartsWith("GET /rss HTTP/1.1\r\n", Assert.Single(requests));
        Assert.Contains("Host: fixture.lan:8080\r\n", requests[0]);

        foreach (var fetch in new Func<Task<FeedResponse>>[]
        {
            () => fetcher.FetchSubscriptionAsync(Guid.NewGuid(), url, default),
            () => fetcher.FetchSubscriptionAsync(owner, sibling, default),
            () => fetcher.FetchAsync(url, default)
        })
        {
            Assert.Contains("Destination blocked", (await Assert.ThrowsAsync<FeedInputException>(fetch)).Message);
        }
        Assert.Single(dials);
    }

    [Fact]
    public async Task InternalFeedsDoNotFollowRedirects()
    {
        var owner = Guid.NewGuid();
        var url = new Uri("http://fixture.lan/rss");
        var requests = new List<string>();
        using var feeds = new InternalFeeds(InternalFeed(owner, url.AbsoluteUri, "10.1.2.3"), (_, _) =>
            new(new FeedWireStream("302 Found\r\nLocation: /other\r\nContent-Length: 0\r\n\r\n", requests)));
        using var fetcher = new PublicHttpFetcher(new HttpClient(new FakeHttpHandler((_, _) =>
            throw new InvalidOperationException("An internal redirect must not fall back to the public transport."))),
            TimeProvider.System, TimeSpan.Zero, feeds);

        Assert.Contains("cannot redirect", (await Assert.ThrowsAsync<FeedInputException>(
            () => fetcher.FetchSubscriptionAsync(owner, url, default))).Message);
        Assert.StartsWith("GET /rss HTTP/1.1\r\n", Assert.Single(requests));
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("169.254.169.254")]
    [InlineData("8.8.8.8")]
    [InlineData("::ffff:10.1.2.3")]
    public void InternalFeedsRejectAddressesOutsideThePrivateLanRanges(string address) =>
        Assert.False(InternalFeeds.IsValid(InternalFeed(Guid.NewGuid(), "http://fixture.lan/rss", address)));

    private static InternalFeedsOptions InternalFeed(Guid owner, string url, string address) =>
        new() { InternalFeeds = [new InternalFeedEntry { OwnerId = owner, Url = url, Address = address }] };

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
        var time = new FakeTimeProvider();
        using var body = new StalledStream();
        using var fetcher = FakeFetcher(_ => Ok(new StreamContent(body)), time);
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var fetch = fetcher.FetchAsync(FeedUrl, guard.Token);
        await body.Started.Task.WaitAsync(guard.Token);

        var tick = TimeSpan.FromTicks(1);
        time.Advance(PublicHttpFetcher.Timeout - tick);
        Assert.False(fetch.IsCompleted);

        time.Advance(tick);
        var exception = await Assert.ThrowsAsync<FeedInputException>(() => fetch);
        Assert.Equal("The feed request timed out.", exception.Message);
        Assert.True(exception.IsTransient);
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
        var service = new NewsSubscriptions(null!, fetcher, null!, TestUsers.User(Guid.NewGuid()));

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
        var service = new NewsSubscriptions(null!, fetcher, null!, TestUsers.User(Guid.NewGuid()));
        var error = await Assert.ThrowsAsync<FeedInputException>(() => service.PreviewRowsAsync(document,
            (_, _) => throw new InvalidOperationException("Invalid OPML must not query subscriptions."), default));
        Assert.Contains(reason, error.Message);
    }

    private static byte[] Xml(string value) => Encoding.UTF8.GetBytes(value);

    internal static PublicHttpFetcher FakeFetcher(Func<Uri, HttpResponseMessage> respond, TimeProvider? timeProvider = null) =>
        FakeFetcher((request, _) => Task.FromResult(respond(request.RequestUri!)), timeProvider: timeProvider);

    internal static PublicHttpFetcher FakeFetcher(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond,
        bool serveRobots = false, TimeSpan? minimumSpacing = null, TimeProvider? timeProvider = null) =>
        new(new HttpClient(new FakeHttpHandler((request, ct) => !serveRobots && request.RequestUri!.AbsolutePath == "/robots.txt"
            ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))
            : respond(request, ct))), timeProvider ?? TimeProvider.System, minimumSpacing ?? TimeSpan.Zero);

    private static HttpResponseMessage Ok(HttpContent content) => new(HttpStatusCode.OK) { Content = content };

    private static HttpResponseMessage Redirect(string url) => Redirect(HttpStatusCode.Redirect, url);

    private static HttpResponseMessage Redirect(HttpStatusCode status, string url) => new(status)
    {
        Headers = { Location = new Uri(url, UriKind.RelativeOrAbsolute) }
    };

    private static ByteArrayContent Content(byte[] body, string contentType) =>
        new(body) { Headers = { { "Content-Type", contentType } } };

    // Mirrors SocketsHttpHandler's automatic decompression, which decodes while the body is read.
    private static Stream Decompressing(string encoding, byte[] body) => encoding switch
    {
        "gzip" => new System.IO.Compression.GZipStream(new MemoryStream(body), System.IO.Compression.CompressionMode.Decompress),
        "deflate" => new System.IO.Compression.DeflateStream(new MemoryStream(body), System.IO.Compression.CompressionMode.Decompress),
        _ => new System.IO.Compression.BrotliStream(new MemoryStream(body), System.IO.Compression.CompressionMode.Decompress)
    };

    private sealed class FakeHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request, cancellationToken);
    }

    private sealed class NonSeekableStream(int size) : MemoryStream(new byte[size])
    {
        public override bool CanSeek => false;
    }

    private sealed class FeedWireStream(string response, List<string> requests)
        : MemoryStream(Encoding.UTF8.GetBytes($"HTTP/1.1 {response}"), writable: false)
    {
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            requests.Add(Encoding.ASCII.GetString(buffer.Span));
            return ValueTask.CompletedTask;
        }
    }

    private sealed class StalledStream : MemoryStream
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override bool CanSeek => false;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            await Task.Delay(System.Threading.Timeout.Infinite, cancellationToken);
            return 0;
        }
    }
}
