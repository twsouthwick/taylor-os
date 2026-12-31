using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TayOs.Feeds;
using TayOs.Plugins;
using TayOs.Services.News;
using Xunit;

namespace TayOs.Provider.Rss.Tests;

public sealed partial class FeedXmlTests
{
    private const string ChannelFeed = "https://www.youtube.com/feeds/videos.xml?channel_id=";
    private const string PlaylistFeed = "https://www.youtube.com/feeds/videos.xml?playlist_id=";

    [Theory]
    [InlineData("https://www.youtube.com/channel/UCtaylorOSdemo1234567890", ChannelFeed + "UCtaylorOSdemo1234567890", "YouTube channel")]
    [InlineData("youtube.com/channel/UCtaylorOSdemo1234567890/videos?view=0", ChannelFeed + "UCtaylorOSdemo1234567890", "YouTube channel")]
    [InlineData("https://m.youtube.com/channel/UCtaylorOSdemo1234567890", ChannelFeed + "UCtaylorOSdemo1234567890", "YouTube channel")]
    [InlineData("https://www.youtube.com/feeds/videos.xml?channel_id=UCtaylorOSdemo1234567890", ChannelFeed + "UCtaylorOSdemo1234567890", "YouTube channel")]
    [InlineData("https://www.youtube.com/playlist?list=PLtaylorOS-demo_playlist01", PlaylistFeed + "PLtaylorOS-demo_playlist01", "YouTube playlist")]
    [InlineData("https://www.youtube.com/watch?v=abcDEF12345&list=PLtaylorOS-demo_playlist01&index=2", PlaylistFeed + "PLtaylorOS-demo_playlist01", "YouTube playlist")]
    public async Task ChannelIdsAndPlaylistsMapToTheirFeedWithoutARequest(string input, string feed, string label)
    {
        // Arrange
        var helper = YouTube();
        var pages = new FixturePages(_ => throw new InvalidOperationException("Nothing is read."));

        // Act
        var resolution = await helper.ResolveAsync(input, pages, default);

        // Assert
        Assert.Null(resolution.Failure);
        Assert.Equal(new FeedSourceCandidate(new Uri(feed), label), Assert.Single(resolution.Candidates));
        Assert.Empty(pages.Requests);
    }

    [Theory]
    [InlineData("https://www.youtube.com/@TaylorOSDemo/videos", "https://www.youtube.com/@TaylorOSDemo", "channel-page.html",
        "UCtaylorOSdemo1234567890", "YouTube channel @TaylorOSDemo")]
    [InlineData("@TaylorOSDemo", "https://www.youtube.com/@TaylorOSDemo", "channel-page.html",
        "UCtaylorOSdemo1234567890", "YouTube channel @TaylorOSDemo")]
    [InlineData("https://www.youtube.com/c/CustomUrl", "https://www.youtube.com/c/CustomUrl", "metadata-only-page.html",
        "UCcustomURLchannel123456", "YouTube channel CustomUrl")]
    [InlineData("https://youtube.com/LegacyName?sub_confirmation=1", "https://www.youtube.com/LegacyName", "metadata-only-page.html",
        "UCcustomURLchannel123456", "YouTube channel LegacyName")]
    public async Task HandlesAndCustomUrlsAreResolvedFromOneChannelPageRead(string input, string page, string fixture,
        string channelId, string label)
    {
        // Arrange
        var helper = YouTube();
        var html = Fixture(fixture);
        var pages = new FixturePages(url => new(url, "text/html", html));

        // Act
        var resolution = await helper.ResolveAsync(input, pages, default);

        // Assert
        Assert.Null(resolution.Failure);
        Assert.Equal(new FeedSourceCandidate(new Uri(ChannelFeed + channelId), label), Assert.Single(resolution.Candidates));
        Assert.Equal([new Uri(page)], pages.Requests);
    }

    [Theory]
    [InlineData("consent-page.html", "https://www.youtube.com/@TaylorOSDemo")]
    [InlineData("channel-page.html", "https://consent.example/")]
    public async Task AHandleWhoseChannelIdIsntFoundAsksForTheChannelLink(string fixture, string responseUrl)
    {
        // Arrange
        var helper = YouTube();
        var response = new FeedSourcePage(new Uri(responseUrl), "text/html", Fixture(fixture));
        var pages = new FixturePages(_ => response);

        // Act
        var resolution = await helper.ResolveAsync("@TaylorOSDemo", pages, default);

        // Assert
        Assert.Empty(resolution.Candidates);
        Assert.StartsWith("The channel ID couldn't be found", resolution.Failure);
        Assert.Contains("https://www.youtube.com/channel/UC… link", resolution.Failure);
    }

    [Theory]
    [InlineData("The feed server returned HTTP 404.")]
    [InlineData("The feed response exceeds 1 MiB.")]
    public async Task AnUnreadableChannelPageReportsTheErrorAndAsksForTheChannelLink(string message)
    {
        // Arrange
        var helper = YouTube();
        var pages = new FixturePages(_ => throw new FeedInputException(message));

        // Act
        var resolution = await helper.ResolveAsync("@TaylorOSDemo", pages, default);

        // Assert
        Assert.Empty(resolution.Candidates);
        Assert.StartsWith($"The channel page couldn't be read: {message}", resolution.Failure);
        Assert.Contains("https://www.youtube.com/channel/UC… link", resolution.Failure);
    }

    [Theory]
    [InlineData("""<link href="https://www.youtube.com/channel/UCtaylorOSdemo1234567890" data-x='a>b' rel="alternate canonical">""")]
    [InlineData("""<meta content="UCtaylorOSdemo1234567890" itemprop="channelId">""")]
    [InlineData("""<meta content='https://www.youtube.com/channel/UCtaylorOSdemo1234567890' name="x" property='og:url'>""")]
    [InlineData("""<script>var d = {"metadata":{"channelMetadataRenderer":{"avatar":{"thumbnails":[{"url":"}"}]},"externalId":"UCtaylorOSdemo1234567890"}}};</script>""")]
    public async Task ChannelIdsAreReadRegardlessOfAttributeOrder(string tag)
    {
        // Arrange
        var helper = YouTube();
        var pages = new FixturePages(url => new(url, "text/html", $"<html><head>{tag}</head></html>"));

        // Act
        var resolution = await helper.ResolveAsync("@TaylorOSDemo", pages, default);

        // Assert
        Assert.Equal(new Uri(ChannelFeed + "UCtaylorOSdemo1234567890"), Assert.Single(resolution.Candidates).Url);
    }

    [Theory]
    [InlineData("""<script>var d = {"related":{"externalId":"UCotherchannel0000000000"}};</script>""")]
    [InlineData("""<link rel="alternate" href="https://www.youtube.com/channel/UCotherchannel0000000000">""")]
    [InlineData("""<meta itemprop="author" content="UCotherchannel0000000000">""")]
    public async Task IdsOutsideThePagesOwnChannelDataAreIgnored(string tag)
    {
        // Arrange
        var helper = YouTube();
        var pages = new FixturePages(url => new(url, "text/html", $"<html><head>{tag}</head></html>"));

        // Act
        var resolution = await helper.ResolveAsync("@TaylorOSDemo", pages, default);

        // Assert
        Assert.Empty(resolution.Candidates);
        Assert.StartsWith("The channel ID couldn't be found", resolution.Failure);
    }

    [Fact]
    public async Task AnOversizedChannelPageIsNotSearched()
    {
        // Arrange
        var helper = YouTube();
        var oversized = new string(' ', 1024 * 1024) + Fixture("channel-page.html");
        var pages = new FixturePages(url => new(url, "text/html", oversized));

        // Act
        var resolution = await helper.ResolveAsync("@TaylorOSDemo", pages, default);

        // Assert
        Assert.Empty(resolution.Candidates);
        Assert.StartsWith("The channel ID couldn't be found", resolution.Failure);
    }

    [Theory]
    [InlineData("https://vimeo.com/channels/staffpicks")]
    [InlineData("https://www.youtube.com.evil.example/@TaylorOSDemo")]
    [InlineData("https://youtu.be/abcDEF12345")]
    [InlineData("ftp://www.youtube.com/@TaylorOSDemo")]
    [InlineData("https://www.youtube.com/watch?v=abcDEF12345")]
    [InlineData("https://www.youtube.com/")]
    [InlineData("https://www.youtube.com/channel/UCshort")]
    [InlineData("https://www.youtube.com/playlist?list=WL")]
    [InlineData("https://www.youtube.com/watch?v=abcDEF12345&list=RDabcDEF12345")]
    [InlineData("https://www.youtube.com/@a")]
    public async Task OtherHostsAndLinksThatArentAChannelOrPlaylistAreRefusedWithoutARequest(string input)
    {
        // Arrange
        var helper = YouTube();
        var pages = new FixturePages(_ => throw new InvalidOperationException("Nothing is read."));

        // Act
        var resolution = await helper.ResolveAsync(input, pages, default);

        // Assert
        Assert.Empty(resolution.Candidates);
        Assert.False(string.IsNullOrWhiteSpace(resolution.Failure));
        Assert.Empty(pages.Requests);
    }

    [Fact]
    public async Task AYouTubeFeedIsReadAsAnOrdinaryAtomFeed()
    {
        // Arrange
        var xml = Fixture("videos.xml");

        // Act
        var feed = await ReadFeedAsync(xml);

        // Assert
        Assert.Equal(new FeedMetadata("Taylor OS Demo", "https://www.youtube.com/channel/UCtaylorOSdemo1234567890"), feed.Metadata);
        var item = Assert.Single(feed.Entries!);
        Assert.Equal("Following feeds in Taylor OS", item.Title);
        Assert.Equal("https://www.youtube.com/watch?v=abcDEF12345", item.Url);
        Assert.Equal(DateTimeOffset.Parse("2026-12-20T15:00:00Z"), item.PublishedAtUtc);
    }

    [Theory]
    [InlineData(ChannelFeed + "UCtaylorOSdemo1234567890", true)]
    [InlineData(PlaylistFeed + "PLtaylorOS-demo_playlist01", true)]
    [InlineData("https://www.youtube.com/@handle", false)]
    public void AddRssExemptsOnlyYouTubeFeedAddressesFromRobots(string address, bool expected)
    {
        // Arrange
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.TayOs.AddRss();
        using var services = builder.Services.BuildServiceProvider();
        var exemptions = services.GetServices<FeedRobotsExemption>();
        var url = new Uri(address);

        // Act
        var exempt = exemptions.Any(exemption => exemption.Matches(url));

        // Assert
        Assert.Equal(expected, exempt);
    }

    private static IFeedSourceHelper YouTube()
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.TayOs.AddRss();
        using var services = builder.Services.BuildServiceProvider();
        using var scope = services.CreateScope();
        return Assert.Single(scope.ServiceProvider.GetServices<IFeedSourceHelper>(), helper => helper.Id == "youtube");
    }

    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "YouTube", name));

    private sealed class FixturePages(Func<Uri, FeedSourcePage> read) : IFeedSourcePageReader
    {
        public List<Uri> Requests { get; } = [];

        public Task<FeedSourcePage> ReadAsync(Uri url, CancellationToken ct)
        {
            Requests.Add(url);
            return Task.FromResult(read(url));
        }
    }
}
