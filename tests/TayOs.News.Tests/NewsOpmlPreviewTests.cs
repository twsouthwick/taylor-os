using System.Net;
using System.Text;
using TayOs.Feeds;
using TayOs.Models;
using TayOs.Services;
using TayOs.Services.News;
using Xunit;

namespace TayOs.News.Tests;

/// <summary>Previews of an uploaded OPML file through <c>user.News.Subscriptions</c>, before anything is followed.</summary>
[Trait("Category", "Unit")]
public sealed class NewsOpmlPreviewTests
{
    [Fact]
    public async Task PreviewClassifiesEachEntryUsesGroupsAndDoesNotFetchCredentialUrls()
    {
        // Arrange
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
        await using var test = new NewsSourceTestHost(request => Ok(new StringContent(
            request.RequestUri!.Host == "bad.example" ? "<html/>" : NewsSourceTestHost.RssFixture)));
        var (user, _) = await test.OpenAsync(stores => stores.Feeds.Seed("https://existing.example/feed", "Existing"));

        // Act
        var rows = (await PreviewAsync(user, Xml(opml))).Rows;

        // Assert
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
        Assert.Equal(["bad.example", "new.example"], Hosts(test));
    }

    [Theory]
    [InlineData("gzip")]
    [InlineData("deflate")]
    [InlineData("br")]
    public async Task CorruptCompressedBodyBecomesARejectedRowWithoutAbortingThePreview(string encoding)
    {
        // Arrange
        var garbage = Enumerable.Range(0, 512).Select(i => (byte)(i * 37 + 11)).ToArray();
        await using var test = new NewsSourceTestHost(request => request.RequestUri!.Host == "corrupt.example"
            ? Ok(new StreamContent(Decompressing(encoding, garbage)))
            : Ok(new StringContent(NewsSourceTestHost.RssFixture)));
        var (user, _) = await test.OpenAsync();
        const string opml = """
            <opml version="2.0"><body>
                <outline xmlUrl="https://corrupt.example/feed"/>
                <outline xmlUrl="https://healthy.example/feed"/>
            </body></opml>
            """;

        // Act
        var rows = (await PreviewAsync(user, Xml(opml))).Rows;

        // Assert
        Assert.Equal([ImportDisposition.Rejected, ImportDisposition.New], rows.Select(row => row.Disposition));
        Assert.Contains("could not be decompressed", rows[0].Reason);
    }

    [Fact]
    public async Task AFeedIsIdentifiedByItsPermanentRedirectTargetWithinAFile()
    {
        // Arrange
        await using var test = new NewsSourceTestHost(request => Redirects(request.RequestUri!));
        var (user, _) = await test.OpenAsync();

        // Act
        var rows = (await PreviewAsync(user, Xml(RedirectingOpml))).Rows;

        // Assert
        Assert.Equal([ImportDisposition.New, ImportDisposition.Duplicate, ImportDisposition.New], rows.Select(row => row.Disposition));
        Assert.Equal("https://new.example/feed", rows[0].Feed?.Url);
        Assert.Contains("entry 1", rows[1].Reason);
        Assert.Equal("https://temp.example/feed", rows[2].Feed?.Url);
    }

    [Fact]
    public async Task AnEntryThatPermanentlyRedirectsToAFollowedFeedIsADuplicateFoundInOneLookup()
    {
        // Arrange
        await using var test = new NewsSourceTestHost(request => Redirects(request.RequestUri!));
        var (user, stores) = await test.OpenAsync(owner => owner.Feeds.Seed("https://new.example/feed", "New"));

        // Act
        var rows = (await PreviewAsync(user, Xml(RedirectingOpml))).Rows;

        // Assert
        Assert.Equal([ImportDisposition.Duplicate, ImportDisposition.Duplicate, ImportDisposition.New], rows.Select(row => row.Disposition));
        Assert.Contains("permanently redirects", rows[0].Reason);
        Assert.Equal(1, stores.Feeds.ExistingLookups);
    }

    [Theory]
    [InlineData("""<!DOCTYPE opml><opml><body/></opml>""")]
    [InlineData("""<!DOCTYPE opml [<!ENTITY xxe SYSTEM "file:///synthetic-fixture.xml">]><opml><body>&xxe;</body></opml>""")]
    [InlineData("""<opml><body><outline xmlUrl="https://feeds.example/feed.xml"/></body></opml>junk""")]
    public async Task RejectsDtdXxeAndMalformedOpmlBeforeLookingUpAnyEntries(string xml)
    {
        // Arrange
        await using var test = new NewsSourceTestHost(_ => throw new InvalidOperationException("Invalid OPML must not fetch feeds."));
        var (user, stores) = await test.OpenAsync();

        // Act
        var error = await Assert.ThrowsAsync<FeedInputException>(() => PreviewAsync(user, Xml(xml)));

        // Assert
        Assert.Contains("not valid XML", error.Message);
        Assert.Equal(0, stores.Feeds.ExistingLookups);
        Assert.Empty(test.Http.Requests);
    }

    [Theory]
    [InlineData("oversized", "exceeds 1 MiB")]
    [InlineData("nested", "nesting")]
    [InlineData("long", "at most 100")]
    public async Task RejectsOversizedDeeplyNestedAndOverlongOpmlBeforePreviewingAnyEntries(string shape, string reason)
    {
        // Arrange
        const string outline = """<outline xmlUrl="https://feeds.example/feed.xml"/>""";
        var document = shape switch
        {
            "oversized" => new byte[FeedAddress.MaxDocumentBytes + 1],
            "nested" => Xml($"<opml><body>{outline}{string.Concat(Enumerable.Repeat("<outline>", 31))}" +
                $"{outline}{string.Concat(Enumerable.Repeat("</outline>", 31))}</body></opml>"),
            _ => Xml($"<opml><body>{string.Concat(Enumerable.Repeat(outline, 101))}</body></opml>")
        };
        await using var test = new NewsSourceTestHost(_ => throw new InvalidOperationException("Invalid OPML must not fetch feeds."));
        var (user, stores) = await test.OpenAsync();

        // Act
        var error = await Assert.ThrowsAsync<FeedInputException>(() => PreviewAsync(user, document));

        // Assert
        Assert.Contains(reason, error.Message);
        Assert.Equal(0, stores.Feeds.ExistingLookups);
        Assert.Empty(test.Http.Requests);
    }

    private const string RedirectingOpml = """
        <opml version="2.0"><body>
            <outline xmlUrl="https://old.example/feed"/>
            <outline xmlUrl="https://new.example/feed"/>
            <outline xmlUrl="https://temp.example/feed"/>
        </body></opml>
        """;

    private static async Task<NewsImportPreview> PreviewAsync(TayOs.Testing.Fakes.TayOsTestHost.OpenedUser user, byte[] document)
    {
        using var file = new MemoryStream(document);
        return await user.News.Subscriptions.PreviewAsync(file);
    }

    private static string[] Hosts(NewsSourceTestHost test) => [.. test.Http.Requests
        .Where(request => request.RequestUri!.AbsolutePath != "/robots.txt")
        .Select(request => request.RequestUri!.Host).Order()];

    private static HttpResponseMessage Redirects(Uri url) => url.AbsoluteUri switch
    {
        "https://old.example/feed" => Redirect(HttpStatusCode.MovedPermanently, "https://moved.example/feed"),
        "https://moved.example/feed" => Redirect(HttpStatusCode.PermanentRedirect, "https://new.example/feed"),
        "https://temp.example/feed" => Redirect(HttpStatusCode.Found, "https://new.example/feed"),
        _ => Ok(new StringContent(NewsSourceTestHost.RssFixture))
    };

    private static byte[] Xml(string value) => Encoding.UTF8.GetBytes(value);

    private static HttpResponseMessage Ok(HttpContent content) => new(HttpStatusCode.OK) { Content = content };

    private static HttpResponseMessage Redirect(HttpStatusCode status, string url) => new(status)
    {
        Headers = { Location = new Uri(url, UriKind.RelativeOrAbsolute) }
    };

    // Mirrors SocketsHttpHandler's automatic decompression, which decodes while the body is read.
    private static Stream Decompressing(string encoding, byte[] body) => encoding switch
    {
        "gzip" => new System.IO.Compression.GZipStream(new MemoryStream(body), System.IO.Compression.CompressionMode.Decompress),
        "deflate" => new System.IO.Compression.DeflateStream(new MemoryStream(body), System.IO.Compression.CompressionMode.Decompress),
        _ => new System.IO.Compression.BrotliStream(new MemoryStream(body), System.IO.Compression.CompressionMode.Decompress)
    };
}
