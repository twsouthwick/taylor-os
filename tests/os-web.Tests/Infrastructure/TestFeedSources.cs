using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using TayOs.Data;
using TayOs.Rss;
using TayOs.Services.News;

namespace TayOs.Tests.Infrastructure;

internal static class TestFeedSources
{
    internal static ServiceProvider Services() => new ServiceCollection().AddTayOsRss()
        .AddSingleton(Substitute.For<IUserDbContextFactory>()).BuildServiceProvider();

    internal static FeedSourceBinder Binder(Guid owner, PublicHttpFetcher fetcher, IServiceProvider services) =>
        new(TestUsers.User(owner), fetcher, services);
}
