using System.Text;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TayOs.Data;
using TayOs.Feeds;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Services.News;
using Xunit;

namespace TayOs.Provider.Rss.Tests;

[Trait("Category", "Unit")]
public sealed partial class FeedXmlTests
{
    [Fact]
    public void OnlyTheBuilderExtensionsAreExportedAsATopLevelType()
    {
        // Arrange
        var assembly = typeof(RssExtensions).Assembly;

        // Act
        var exported = assembly.GetExportedTypes();

        // Assert
        Assert.Equal(typeof(RssExtensions), Assert.Single(exported, type => !type.IsNested));
    }

    [Fact]
    public async Task OpmlOutlinesAreFlattenedUnderTheirNearestNamedFolder()
    {
        // Arrange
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

        // Act
        var result = await ReadOpmlAsync(opml);

        // Assert
        Assert.Equal(
        [
            new OpmlEntry("https://top.example/feed", null),
            new OpmlEntry("https://tech.example/feed", "Tech"),
            new OpmlEntry("https://lang.example/feed", "Languages"),
            new OpmlEntry("https://unnamed.example/feed", null),
            new OpmlEntry("https://parent.example/feed", null),
            new OpmlEntry("https://child.example/feed", null),
            new OpmlEntry(null, null)
        ], result.Entries);
    }

    [Fact]
    public async Task FolderLabelsAreLimitedTo256Characters()
    {
        // Arrange
        var label = new string('g', 300);
        var opml = $"""<opml><body><outline text="{label}"><outline xmlUrl="https://feeds.example/feed"/></outline></body></opml>""";

        // Act
        var result = await ReadOpmlAsync(opml);

        // Assert
        var entry = Assert.Single(result.Entries!);
        Assert.Equal(label[..256], entry.Group);
    }

    [Fact]
    public async Task FoldersDoNotCountTowardTheEntryLimit()
    {
        // Arrange
        const int feedLimit = 100;
        var feeds = string.Concat(Enumerable.Range(0, feedLimit)
            .Select(i => $"""<outline xmlUrl="https://feeds.example/{i}"/>"""));
        var opml = $"""<opml><body><outline text="All">{feeds}</outline></body></opml>""";

        // Act
        var result = await ReadOpmlAsync(opml);

        // Assert
        Assert.Equal(feedLimit, result.Entries!.Count);
    }

    [Theory]
    [InlineData("""<rss version="2.0"><channel/></rss>""")]
    [InlineData("""<opml version="2.0"><head/></opml>""")]
    public async Task DocumentsThatAreNotOpmlWithABodyAreRejected(string xml)
    {
        // Arrange

        // Act
        var exception = await Record.ExceptionAsync(() => ReadOpmlAsync(xml));

        // Assert
        Assert.Contains("OPML document with a body", Assert.IsType<FeedInputException>(exception).Message);
    }

    private static Task<FeedRead<OpmlEntry, string>> ReadOpmlAsync(string xml) =>
        ReadAsync<IFeedListFeature, FeedRead<OpmlEntry, string>>(FeedSourceKind.Opml, Xml(xml), null, feature => feature.ReadAsync(default));

    private static Task<FeedRead<FeedItem, FeedMetadata>> ReadFeedAsync(string xml) => ReadFeedAsync(Xml(xml));

    private static Task<FeedRead<FeedItem, FeedMetadata>> ReadFeedAsync(byte[] xml, string? charset = null) =>
        ReadAsync<IFeedEntriesFeature, FeedRead<FeedItem, FeedMetadata>>(FeedSourceKind.Feed, xml, charset, feature => feature.ReadAsync(default));

    private static async Task<TResult> ReadAsync<TFeature, TResult>(FeedSourceKind kind, byte[] xml, string? charset,
        Func<TFeature, Task<TResult>> read, Uri? feedUrl = null) where TFeature : class
    {
        var url = feedUrl ?? FeedUrl;
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.TayOs.AddRss();
        builder.Services.AddSingleton<IUserDbContextFactory, UnavailableContextFactory>();
        await using var services = builder.Services.BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();
        var features = new FeatureCollection();
        var context = new TestFeedContext(new TestFeedSource(Guid.Empty, kind, url, features), scope.ServiceProvider,
            Guid.NewGuid(), (validators, _) =>
            {
                Assert.Null(validators);
                return Task.FromResult(new FeedResponse(url, url, xml, charset, new FeedValidators(url.AbsoluteUri, null, null)));
            });
        await scope.ServiceProvider.GetRequiredService<IFeatureChain<IFeedFeatureContext>>().AddFeaturesAsync(context, default);
        return await read(Assert.IsAssignableFrom<TFeature>(features.Get<TFeature>()));
    }

    private static byte[] Xml(string value) => Encoding.UTF8.GetBytes(value);

    [Theory]
    [InlineData("feed", "Feed", true)]
    [InlineData("other", "Other", false)]
    public async Task ASourceWithAMissingRequiredCredentialOrAnUnsupportedKindBindsNoReadFeature(
        string kindId, string kindLabel, bool credentialRequired)
    {
        // Arrange
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.TayOs.AddRss();
        builder.Services.AddSingleton<IUserDbContextFactory, UnavailableContextFactory>();
        await using var services = builder.Services.BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();
        var chain = scope.ServiceProvider.GetRequiredService<IFeatureChain<IFeedFeatureContext>>();
        var features = new FeatureCollection();
        var source = new TestFeedSource(Guid.NewGuid(), new(kindId, kindLabel), FeedUrl, features);
        var context = new TestFeedContext(source, scope.ServiceProvider, Guid.NewGuid(),
            (_, _) => throw new InvalidOperationException("Nothing reads."))
        {
            CredentialRequired = credentialRequired
        };

        // Act
        await chain.AddFeaturesAsync(context, default);

        // Assert
        Assert.Empty(features);
    }

    private sealed record TestFeedSource(Guid Id, FeedSourceKind Kind, Uri Url, IFeatureCollection Features) : IFeedSource
    {
        public string Title => Url.Host;
        public Microsoft.Extensions.Primitives.IChangeToken ChangeToken => Microsoft.Extensions.FileProviders.NullChangeToken.Singleton;
    }

    private sealed record TestFeedContext(IFeedSource Host, IServiceProvider Services, Guid OwnerId,
        Func<FeedValidators?, CancellationToken, Task<FeedResponse>> Fetch) : IFeedFeatureContext
    {
        public ITayOsUser User { get; } = new TestUser(OwnerId);
        public Guid CredentialRevision => Guid.Empty;
        public bool CredentialRequired { get; init; }
        public IFeedCredential? Credential => null;
        public Task<FeedResponse> FetchAsync(FeedValidators? validators, CancellationToken ct) => Fetch(validators, ct);
    }

    private sealed record TestUser(Guid Id) : ITayOsUser
    {
        public IFeatureCollection Features { get; } = new FeatureCollection { [typeof(IUserProviders)] = new RssChoice() };
        public Microsoft.Extensions.Primitives.IChangeToken ChangeToken => Microsoft.Extensions.FileProviders.NullChangeToken.Singleton;
    }

    private sealed class RssChoice : IUserProviders
    {
        public Task<bool> IsEnabledAsync(string providerId, CancellationToken ct) => Task.FromResult(providerId == "rss");
        public Task<IReadOnlyList<IntegrationProviderChoice>> ListAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task SetEnabledAsync(string providerId, bool enabled, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class UnavailableContextFactory : IUserDbContextFactory
    {
        public Task<TayOsDbContextBase> CreateDbContextAsync(CancellationToken cancellationToken) =>
            throw new InvalidOperationException("An unsaved feed preview does not use the database.");
    }
}
