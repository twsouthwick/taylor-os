using System.Text;
using TayOs.Feeds;
using TayOs.Services.News;
using Xunit;

namespace TayOs.Rss.Tests;

[Trait("Category", "Unit")]
public sealed partial class FeedXmlTests
{
    [Fact]
    public void OpmlOutlinesAreFlattenedUnderTheirNearestNamedFolder()
    {
        const string opml = """
            <opml version="2.0"><body>
              <outline xmlUrl="https://top.example/feed"/>
              <outline text=" Tech " title="Ignored">
                <outline xmlUrl="https://tech.example/feed"/>
                <outline title="Languages">
                  <outline xmlUrl="https://lang.example/feed"/>
                </outline>
              </outline>
              <outline text=" ">
                <outline xmlUrl="https://unnamed.example/feed"/>
              </outline>
              <outline text="Feed with children" xmlUrl="https://parent.example/feed">
                <outline xmlUrl="https://child.example/feed"/>
              </outline>
              <outline type="folder" text="Empty"/>
              <outline type="rss" text="Missing URL"/>
            </body></opml>
            """;

        Assert.Equal(
        [
            new OpmlEntry("https://top.example/feed", null),
            new OpmlEntry("https://tech.example/feed", "Tech"),
            new OpmlEntry("https://lang.example/feed", "Languages"),
            new OpmlEntry("https://unnamed.example/feed", null),
            new OpmlEntry("https://parent.example/feed", null),
            new OpmlEntry("https://child.example/feed", null),
            new OpmlEntry(null, null)
        ], FeedXml.ReadOpml(Xml(opml)));
    }

    [Fact]
    public void FolderLabelsAreLimitedTo256Characters()
    {
        var label = new string('g', 300);

        var entry = Assert.Single(FeedXml.ReadOpml(Xml(
            $"""<opml><body><outline text="{label}"><outline xmlUrl="https://feeds.example/feed"/></outline></body></opml>""")));

        Assert.Equal(label[..256], entry.Group);
    }

    [Fact]
    public void FoldersDoNotCountTowardTheEntryLimit()
    {
        var feeds = string.Concat(Enumerable.Range(0, FeedXml.MaxOpmlEntries)
            .Select(i => $"""<outline xmlUrl="https://feeds.example/{i}"/>"""));

        var entries = FeedXml.ReadOpml(Xml($"""<opml><body><outline text="All">{feeds}</outline></body></opml>"""));

        Assert.Equal(FeedXml.MaxOpmlEntries, entries.Count);
    }

    [Theory]
    [InlineData("""<rss version="2.0"><channel/></rss>""")]
    [InlineData("""<opml version="2.0"><head/></opml>""")]
    public void DocumentsThatAreNotOpmlWithABodyAreRejected(string xml) =>
        Assert.Contains("OPML document with a body", Assert.Throws<FeedInputException>(() => FeedXml.ReadOpml(Xml(xml))).Message);

    private static byte[] Xml(string value) => Encoding.UTF8.GetBytes(value);
}
