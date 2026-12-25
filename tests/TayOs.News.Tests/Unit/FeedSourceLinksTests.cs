using System.Net;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using TayOs.Data;
using TayOs.Provider.Rss;
using TayOs.Plugins;
using TayOs.Services;
using TayOs.Services.News;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class FeedSourceLinksTests
{
    private const string FeedUrl = "https://publisher.example/feed";
    private const string Rss = """
        <rss version="2.0"><channel><title>Publisher</title><link>https://publisher.example/</link><description>Fixture</description>
        <item><guid>one</guid><title>Headline</title><link>https://publisher.example/one</link></item></channel></rss>
        """;

    [Fact]
    public async Task ADecoratorLinkWrapsTheProvidersReadFeature()
    {
        using var fetcher = NewsFeedTests.FakeFetcher(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Rss) });
        await using var services = Services(tayOs => tayOs.AddFeatureProvider<IFeedFeatureContext, PrefixTitles>(order: 10));
        await using var scope = services.CreateAsyncScope();
        var binder = TestFeedSources.Binder(Guid.NewGuid(), fetcher, scope.ServiceProvider);

        var source = await binder.PreviewAsync(FeedSourceKind.Feed, new Uri(FeedUrl), default);
        var read = await source.Features.GetRequiredFeature<IFeedEntriesFeature>().ReadAsync(default);

        Assert.IsType<PrefixTitles.Feature>(source.Features.Get<IFeedEntriesFeature>());
        Assert.Equal("Decorated: Headline", Assert.Single(read.Entries!).Title);
    }

    [Fact]
    public async Task APausedSourceIsMarkedAndBindsNoReadFeatureEvenIfAnOuterWrapperAddsOne()
    {
        using var fetcher = NewsFeedTests.FakeFetcher(_ => throw new InvalidOperationException("A paused source isn't fetched."));
        await using var services = Services(tayOs => tayOs.AddFeatureProvider<IFeedFeatureContext, AddReadAfterNext>(order: int.MinValue));
        await using var scope = services.CreateAsyncScope();
        var binder = TestFeedSources.Binder(Guid.NewGuid(), fetcher, scope.ServiceProvider);

        var paused = await BindAsync(binder, paused: true);
        var active = await BindAsync(binder, paused: false);

        Assert.NotNull(paused.Features.Get<PausedFeedSource>());
        Assert.Null(paused.Features.Get<FeedSignInRequired>());
        Assert.Null(paused.Features.Get<IFeedEntriesFeature>());
        Assert.Null(active.Features.Get<PausedFeedSource>());
        Assert.NotNull(active.Features.Get<IFeedEntriesFeature>());
    }

    [Fact]
    public async Task ASourceWhoseRequiredCredentialCouldntBeReadIsMarkedForSignIn()
    {
        using var fetcher = NewsFeedTests.FakeFetcher(_ => throw new InvalidOperationException("Nothing is fetched."));
        await using var services = Services(tayOs => tayOs.AddFeatureProvider<IFeedFeatureContext, AddReadAfterNext>(order: int.MinValue));
        await using var scope = services.CreateAsyncScope();
        var binder = TestFeedSources.Binder(Guid.NewGuid(), fetcher, scope.ServiceProvider);

        var source = await BindAsync(binder, paused: false, credentialRequired: true);

        Assert.NotNull(source.Features.Get<FeedSignInRequired>());
        Assert.Null(source.Features.Get<IFeedEntriesFeature>());
    }

    // The source is bound like a followed one but read like a preview, so the substitute database is never used.
    private static async Task<IFeedSource> BindAsync(FeedSourceBinder binder, bool paused, bool credentialRequired = false) =>
        await binder.BindAsync(FeedSourceKind.Feed, new Uri(FeedUrl), Guid.Empty, "Publisher", NullChangeToken.Singleton,
            default, Guid.NewGuid(), credentialRequired, paused: paused);

    private static ServiceProvider Services(Action<ITayOsBuilder> configure)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.TayOs.AddRss().AddNewsFeedSources();
        configure(builder.TayOs);
        return builder.Services.AddSingleton(Substitute.For<IUserDbContextFactory>()).BuildServiceProvider();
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
