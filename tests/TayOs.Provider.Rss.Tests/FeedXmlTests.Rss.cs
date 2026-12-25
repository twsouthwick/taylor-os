using System.Text;
using TayOs.Feeds;
using TayOs.Services.News;
using Xunit;

namespace TayOs.Provider.Rss.Tests;

public sealed partial class FeedXmlTests
{
    private const string Rss = """<rss version="2.0"><channel><title>Synthetic RSS</title><link>https://publisher.example/</link><description>Fixture</description></channel></rss>""";
    private static readonly Uri FeedUrl = new("https://feeds.example/feed.xml");

    [Fact]
    public async Task ReadsRssAndAtomMetadataIncludingRelativeAlternateLinks()
    {
        Assert.Equal(new FeedMetadata("Synthetic RSS", "https://publisher.example/"), (await ReadFeedAsync(Rss)).Metadata);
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
            (await ReadFeedAsync(atom)).Metadata);
        await Assert.ThrowsAsync<FeedInputException>(() => ReadFeedAsync("<html><title>A page</title></html>"));
    }

    [Fact]
    public async Task AtomUsesThePublisherIdNotTheLinkOrTitleForEntryIdentity()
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
        var original = Assert.Single((await ReadFeedAsync(atom)).Entries!);
        var revisedXml = atom.Replace("Headline", "Revised headline").Replace("href=\"one\"", "href=\"two\"");
        var revised = Assert.Single((await ReadFeedAsync(revisedXml)).Entries!);
        Assert.Equal("https://feeds.example/publication/articles/one", original.Url);
        Assert.Equal(new DateTimeOffset(2026, 12, 17, 9, 0, 0, TimeSpan.Zero), original.PublishedAtUtc);
        Assert.Equal(original.Key, revised.Key);
        Assert.Equal("Revised headline", revised.Title);
    }

    [Fact]
    public async Task HtmlExcerptsBecomePlainTextBeforeTruncation()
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
        var excerpts = (await ReadFeedAsync(rss)).Entries!.Select(item => item.Excerpt).ToArray();
        Assert.Equal("Fish & chips <not a tag>", excerpts[0]);
        Assert.Equal(1024, excerpts[1]!.Length);
        Assert.StartsWith("word word", excerpts[1]);
        Assert.Equal(new[] { "Café news", "Literal <b> text" },
            (await ReadFeedAsync(atom)).Entries!.Select(item => item.Excerpt));
    }

    [Fact]
    public async Task ArticleLinksKeepFragmentsSoGuidlessItemsOnOnePageStayDistinct()
    {
        const string rss = """
            <rss version="2.0"><channel><title>T</title><link>https://p.example/#home</link><description>D</description>
              <item><title>One</title><link>/page#one</link></item>
              <item><title>Two</title><link>/page#two</link></item>
              <item><guid>id</guid><title>Three</title><link>https://p.example/page#three</link></item>
            </channel></rss>
            """;
        var result = await ReadFeedAsync(rss);
        var items = result.Entries!;
        Assert.Equal(new[] { "https://feeds.example/page#one", "https://feeds.example/page#two", "https://p.example/page#three" },
            items.Select(item => item.Url));
        Assert.Equal(3, items.Select(item => item.Key).Distinct().Count());
        Assert.Equal("https://p.example/", result.Metadata?.SiteUrl);
        Assert.Equal("https://p.example/feed", FeedAddress.Parse("https://p.example/feed#x").AbsoluteUri);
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
    public async Task RejectsFeedsMissingRequiredFeedLevelMetadata(string xml, string reason) =>
        Assert.Contains(reason, (await Assert.ThrowsAsync<FeedInputException>(() => ReadFeedAsync(xml))).Message);

    [Fact]
    public async Task UsesTheHttpCharsetWhenTheBodyHasNoByteOrderMark()
    {
        var latin1 = Encoding.Latin1.GetBytes(Rss.Replace("Synthetic RSS", "Café Ñews"));
        Assert.Equal("Café Ñews", (await ReadFeedAsync(latin1, "iso-8859-1")).Metadata?.Title);
        await Assert.ThrowsAsync<FeedInputException>(() => ReadFeedAsync(latin1));
        var utf8WithBom = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(Rss.Replace("Synthetic RSS", "Café"))).ToArray();
        Assert.Equal("Café", (await ReadFeedAsync(utf8WithBom, "iso-8859-1")).Metadata?.Title);
        Assert.Contains("unsupported character set",
            (await Assert.ThrowsAsync<FeedInputException>(() => ReadFeedAsync(Xml(Rss), "x-not-a-charset"))).Message);
        Assert.Contains("declared character set",
            (await Assert.ThrowsAsync<FeedInputException>(() => ReadFeedAsync(latin1, "utf-8"))).Message);
    }

    [Theory]
    [InlineData("""<!DOCTYPE rss><rss/>""")]
    [InlineData("""<!DOCTYPE rss [<!ENTITY xxe SYSTEM "file:///synthetic-fixture.xml">]><rss>&xxe;</rss>""")]
    [InlineData("""<rss/>junk""")]
    public async Task RejectsDtdXxeAndMalformedXml(string xml) =>
        Assert.Contains("not valid XML", (await Assert.ThrowsAsync<FeedInputException>(() => ReadFeedAsync(xml))).Message);
}
