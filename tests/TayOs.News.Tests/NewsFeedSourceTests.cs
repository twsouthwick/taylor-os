using TayOs.Plugins;
using TayOs.Services;
using TayOs.Services.News;
using Xunit;
using static TayOs.News.Tests.NewsSourceTestHost;

namespace TayOs.News.Tests;

[Trait("Category", "Unit")]
public sealed class NewsFeedSourceTests
{
    [Fact]
    public async Task EditingAFeedRebindsItAndReleasesTheOldBindingsResources()
    {
        // Arrange
        await using var test = new NewsSourceTestHost(configure: tayOs => tayOs.AddFeatureProvider<IFeedFeatureContext, TrackResource>(order: 10));
        var id = Guid.Empty;
        var (user, _) = await test.OpenAsync(stores => id = stores.Feeds.Seed(FeedUrl, "reader"));
        var original = Assert.IsType<FeedResource>(Assert.IsAssignableFrom<IFeedSource>(await user.ReadFeedAsync(id, default)).Features.Get<FeedResource>());
        var feed = Assert.Single(await user.News.Subscriptions.ListAsync());

        // Act
        var result = await user.News.Subscriptions.EditAsync(id, feed.Version, "Renamed", null, false);

        // Assert
        Assert.Equal(NewsEditResult.Updated, result);
        var source = Assert.IsAssignableFrom<IFeedSource>(await user.ReadFeedAsync(id, default));
        var replacement = Assert.IsType<FeedResource>(source.Features.Get<FeedResource>());
        Assert.Equal(("Renamed", true, false), (source.Title, original.Released, replacement.Released));
    }

    [Fact]
    public async Task UnfollowingAFeedRemovesItsSourceAndReleasesItsResources()
    {
        // Arrange
        await using var test = new NewsSourceTestHost(configure: tayOs => tayOs.AddFeatureProvider<IFeedFeatureContext, TrackResource>(order: 10));
        var id = Guid.Empty;
        var (user, _) = await test.OpenAsync(stores => id = stores.Feeds.Seed(FeedUrl, "reader"));
        var resource = Assert.IsType<FeedResource>(Assert.IsAssignableFrom<IFeedSource>(await user.ReadFeedAsync(id, default)).Features.Get<FeedResource>());

        // Act
        var removed = await user.News.Subscriptions.RemoveAsync(id);

        // Assert
        Assert.True(removed);
        Assert.Null(await user.ReadFeedAsync(id, default));
        Assert.True(resource.Released);
    }

    [Fact]
    public async Task UnfollowingAListRemovesItsSourceAndTheFeedsItAdded()
    {
        // Arrange
        await using var test = new NewsSourceTestHost();
        Guid list = default, member = default, own = default;
        var (user, _) = await test.OpenAsync(stores =>
        {
            list = stores.Lists.Seed("https://lists.example/reading.opml", "Reading list");
            member = stores.Feeds.Seed(FeedUrl, "reader", opmlListId: list);
            own = stores.Feeds.Seed("https://feeds.example/other.xml", "other");
        });
        Assert.Equal(3, (await user.ReadFeedsAsync(default)).Count);

        // Act
        var removed = await user.News.Subscriptions.UnfollowOpmlAsync(list);

        // Assert
        Assert.True(removed);
        var remaining = Assert.Single(await user.ReadFeedsAsync(default));
        Assert.Equal((own, FeedSourceKind.Feed), (remaining.Id, remaining.Kind));
        Assert.Null(await user.ReadFeedAsync(member, default));
    }

    private sealed class TrackResource : IFeatureProvider<IFeedFeatureContext>
    {
        public ValueTask AddFeaturesAsync(IFeedFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            var resource = new FeedResource();
            context.RegisterForDispose(resource);
            context.Host.Features.Set(resource);
            return next();
        }
    }

    private sealed class FeedResource : IAsyncDisposable
    {
        public bool Released { get; private set; }

        public ValueTask DisposeAsync()
        {
            Released = true;
            return ValueTask.CompletedTask;
        }
    }
}
