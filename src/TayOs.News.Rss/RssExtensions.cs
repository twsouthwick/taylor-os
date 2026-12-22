using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Data;
using TayOs.Feeds;
using TayOs.Plugins;

namespace TayOs.News.Rss;

public static class RssExtensions
{
    extension(ITayOsBuilder builder)
    {
        public ITayOsBuilder AddRss()
        {
            builder.Builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<IDbFeedStateCleanup, RssFeedStateCleanup>());
            return builder.AddFeedProvider(FeedSourceKind.Feed, services => new RssFeedProvider(FeedSourceKind.Feed,
                services.GetRequiredService<IUserDbContextFactory>()))
            .AddFeedProvider(FeedSourceKind.Opml, services => new RssFeedProvider(FeedSourceKind.Opml,
                services.GetRequiredService<IUserDbContextFactory>()))
                .AddDbModelPlugin<RssFeedStateModel>();
        }
    }
}
