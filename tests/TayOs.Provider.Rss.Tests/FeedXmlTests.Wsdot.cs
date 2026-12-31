using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TayOs.Feeds;
using TayOs.Plugins;
using TayOs.Services.News;
using Xunit;

namespace TayOs.Provider.Rss.Tests;

public sealed partial class FeedXmlTests
{
    [Fact]
    public void AddRssRegistersWsdotOnceAlongsideOtherHelpers()
    {
        // Arrange
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.TayOs.AddFeedSourceHelper<AnotherSourceHelper>().AddRss().AddRss();
        using var services = builder.Services.BuildServiceProvider();
        using var scope = services.CreateScope();

        // Act
        var helpers = scope.ServiceProvider.GetServices<IFeedSourceHelper>().ToArray();

        // Assert
        var wsdot = Assert.Single(helpers, helper => helper.Id == "wsdot-news");
        Assert.Equal("WSDOT news", wsdot.Title);
        Assert.Contains("WSDOT", wsdot.Prompt);
        Assert.Equal("https://wsdot.wa.gov/", wsdot.Placeholder);
    }

    [Fact]
    public void WsdotAppearsInDisplayOrderAfterAnEarlierHelper()
    {
        // Arrange
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.TayOs.AddFeedSourceHelper<AnotherSourceHelper>().AddRss().AddRss();
        using var services = builder.Services.BuildServiceProvider();
        using var scope = services.CreateScope();
        var helpers = scope.ServiceProvider.GetServices<IFeedSourceHelper>().ToArray();
        var wsdot = Assert.Single(helpers, helper => helper.Id == "wsdot-news");

        // Act
        var ordered = helpers.InDisplayOrder();

        // Assert
        Assert.Same(wsdot, Assert.Single(ordered, helper => helper.Id == "wsdot-news"));
        Assert.IsType<AnotherSourceHelper>(ordered[0]);
    }

    [Theory]
    [InlineData("WSDOT")]
    [InlineData("  wSdOt \t")]
    [InlineData("https://wsdot.wa.gov/")]
    [InlineData("  HTTPS://WSDOT.WA.GOV  ")]
    public async Task WsdotFindsTheOfficialFeedWithoutReadingPages(string input)
    {
        // Arrange
        var pages = new NoWsdotPages();

        // Act
        var resolution = await ResolveWsdotAsync(input, pages);

        // Assert
        Assert.Null(resolution.Failure);
        Assert.Equal(new FeedSourceCandidate(new Uri("https://wsdot.wa.gov/rss.xml"), "WSDOT news"),
            Assert.Single(resolution.Candidates));
        Assert.Equal(0, pages.Reads);
    }

    [Theory]
    [InlineData("local news")]
    [InlineData("https://wsdot.wa.gov/travel/real-time/map/")]
    [InlineData("https://images.wsdot.wa.gov/nw/005vc16430.jpg")]
    [InlineData("https://wsdot.wa.gov.example/")]
    [InlineData("http://wsdot.wa.gov/")]
    public async Task WsdotRejectsUnrelatedInputWithACorrectionWithoutReadingPages(string input)
    {
        // Arrange
        var pages = new NoWsdotPages();

        // Act
        var resolution = await ResolveWsdotAsync(input, pages);

        // Assert
        Assert.Empty(resolution.Candidates);
        Assert.Contains("Type WSDOT or paste https://wsdot.wa.gov/", resolution.Failure);
        Assert.Equal(0, pages.Reads);
    }

    [Fact]
    public async Task OrdinaryRssIngestionKeepsTheWsdotPressReleaseLink()
    {
        // Arrange
        var feedUrl = new Uri("https://wsdot.wa.gov/rss.xml");
        const string article = "https://wsdot.wa.gov/about/news/2026/weekend-bridge-maintenance-planned";
        var fixture = $"""
            <rss version="2.0">
              <channel>
                <title>WSDOT news</title>
                <link>https://wsdot.wa.gov/</link>
                <description>Washington State Department of Transportation press releases</description>
                <item>
                  <title>Weekend bridge maintenance planned</title>
                  <link>{article}</link>
                  <guid isPermaLink="false">wsdot-press-release-fixture-1</guid>
                  <pubDate>Fri, 18 Dec 2026 17:00:00 GMT</pubDate>
                  <description>Drivers should plan for lane closures.</description>
                </item>
              </channel>
            </rss>
            """;
        // Act
        var result = await ReadAsync<IFeedEntriesFeature, FeedRead<FeedItem, FeedMetadata>>(
            FeedSourceKind.Feed, Xml(fixture), null, feature => feature.ReadAsync(default), feedUrl);

        // Assert
        var item = Assert.Single(result.Entries!);
        Assert.Equal("Weekend bridge maintenance planned", item.Title);
        Assert.Equal(article, item.Url);
    }

    private static async Task<FeedSourceResolution> ResolveWsdotAsync(string input, NoWsdotPages pages)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.TayOs.AddRss();
        using var services = builder.Services.BuildServiceProvider();
        using var scope = services.CreateScope();
        var helper = Assert.Single(scope.ServiceProvider.GetServices<IFeedSourceHelper>(), helper => helper.Id == "wsdot-news");
        return await helper.ResolveAsync(input, pages, default);
    }

    private sealed class NoWsdotPages : IFeedSourcePageReader
    {
        public int Reads { get; private set; }

        public Task<FeedSourcePage> ReadAsync(Uri url, CancellationToken ct)
        {
            Reads++;
            throw new InvalidOperationException("WSDOT discovery does not read pages.");
        }
    }

    private sealed class AnotherSourceHelper : IFeedSourceHelper
    {
        public string Id => "another-site";
        public string Title => "Another site";
        public string Prompt => "Enter a name";
        public string? Placeholder => null;

        public Task<FeedSourceResolution> ResolveAsync(string input, IFeedSourcePageReader pages, CancellationToken ct) =>
            Task.FromResult(FeedSourceResolution.Found());
    }
}
