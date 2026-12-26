using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Data;
using TayOs.Feeds;
using TayOs.Plugins;

namespace TayOs.Provider.Rss;

public static class RssExtensions
{
    extension(ITayOsBuilder builder)
    {
        public ITayOsBuilder AddRss()
        {
            builder.Builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IDbFeedStateCleanup, RssFeedStateCleanup>());
            return builder.AddIntegrationProvider(RssFeedProvider.Registration)
                .AddFeatureProvider<IFeedFeatureContext, RssFeedProvider>()
                .AddDbModelPlugin<RssFeedStateModel>()
                .AddFeedSourceHelper<YouTubeSourceHelper>()
                .AddFeedSourceHelper<WsdotSourceHelper>()
                .AddFeedSourceHelper<HackerNewsSourceHelper>()
                .AddFeedSourceHelper<GitHubSourceHelper>()
                .AddFeedSourceHelper<MastodonSourceHelper>()
                .AddFeedSourceHelper<BlueskySourceHelper>()
                .AddFeedRobotsExemption(YouTubeSourceHelper.FeedBase);
        }
    }
}
