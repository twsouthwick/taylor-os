using Microsoft.AspNetCore.Http.Features;
using NSubstitute;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Services.News;
using Xunit;

namespace TayOs.News.Tests;

/// <summary>Links on a followed feed's chain, read through the opened user.</summary>
[Trait("Category", "Unit")]
public sealed class NewsFeedLinkTests
{
    private const string FeedUrl = "https://publisher.example/feed";
    private const string Rss = """
        <rss version="2.0"><channel><title>Publisher</title><link>https://publisher.example/</link><description>Fixture</description>
        <item><guid>one</guid><title>Headline</title><link>https://publisher.example/one</link></item></channel></rss>
        """;

    [Fact]
    public async Task ADecoratorLinkWrapsTheProvidersReadFeature()
    {
        // Arrange
        await using var test = new NewsSourceTestHost(_ => NewsSourceTestHost.Rss(Rss),
            tayOs => tayOs.AddFeatureProvider<IFeedFeatureContext, PrefixTitles>(order: 10));
        Guid feed = default;
        var (user, _) = await test.OpenAsync(stores => feed = stores.Feeds.Seed(FeedUrl, "Publisher"));
        var source = await user.ReadFeedAsync(feed, default);

        // Act
        var read = await source!.Features.GetRequiredFeature<IFeedEntriesFeature>().ReadAsync(default);

        // Assert
        Assert.IsType<PrefixTitles.Feature>(source.Features.Get<IFeedEntriesFeature>());
        Assert.Equal("Decorated: Headline", Assert.Single(read.Entries!).Title);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task AnUnreadableSourceBindsNoReadFeatureEvenIfAnOuterWrapperAddsOne(bool paused, bool signInRequired)
    {
        // Arrange
        await using var test = new NewsSourceTestHost(_ => throw new InvalidOperationException("An unreadable source isn't fetched."),
            tayOs => tayOs.AddFeatureProvider<IFeedFeatureContext, AddReadAfterNext>(order: int.MinValue));
        Guid feed = default, active = default;
        var (user, _) = await test.OpenAsync(stores =>
        {
            // A required sign-in that was never saved can't be read.
            feed = stores.Feeds.Seed(FeedUrl, "Publisher", paused: paused,
                feedCredentialOrigin: signInRequired ? "https://publisher.example" : null);
            active = stores.Feeds.Seed("https://publisher.example/other", "Other");
        });

        // Act
        var source = await user.ReadFeedAsync(feed, default);

        // Assert
        Assert.NotNull(source);
        Assert.Null(source.Features.Get<IFeedEntriesFeature>());
        Assert.Null(source.Features.Get<IFeedListFeature>());
        Assert.NotNull((await user.ReadFeedAsync(active, default))!.Features.Get<IFeedEntriesFeature>());
        Assert.Empty(test.Http.Requests);
    }

    /// <summary>A module decorator that wraps the provider's entries feature.</summary>
    private sealed class PrefixTitles : IFeatureProvider<IFeedFeatureContext>
    {
        public ValueTask AddFeaturesAsync(IFeedFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            var features = context.Host.Features;
            if (features.Get<IFeedEntriesFeature>() is { } inner)
                features.Set<IFeedEntriesFeature>(new Feature(inner));
            return next();
        }

        internal sealed class Feature(IFeedEntriesFeature inner) : IFeedEntriesFeature
        {
            public async Task<FeedRead<FeedItem, FeedMetadata>> ReadAsync(CancellationToken ct)
            {
                var read = await inner.ReadAsync(ct);
                return read with { Entries = read.Entries?.Select(item => item with { Title = $"Decorated: {item.Title}" }).ToArray() };
            }
        }
    }

    private sealed class AddReadAfterNext : IFeatureProvider<IFeedFeatureContext>
    {
        public async ValueTask AddFeaturesAsync(IFeedFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            await next();
            context.Host.Features.Set(Substitute.For<IFeedEntriesFeature>());
        }
    }
}
