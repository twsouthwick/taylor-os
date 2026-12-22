using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using TayOs.Data;
using TayOs.News.Rss;
using TayOs.Plugins;
using TayOs.Services.News;

namespace TayOs.Tests.Infrastructure;

internal static class TestFeedSources
{
    internal static ServiceProvider Services()
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.TayOs.AddRss();
        return builder.Services.AddSingleton(Substitute.For<IUserDbContextFactory>()).BuildServiceProvider();
    }

    internal static void Register(IServiceCollection services)
    {
        var builder = Substitute.For<IHostApplicationBuilder>();
        builder.Services.Returns(services);
        builder.Properties.Returns(new Dictionary<object, object>());
        builder.TayOs.AddRss().AddNewsModel();
    }

    internal static FeedSourceBinder Binder(Guid owner, PublicHttpFetcher fetcher, IServiceProvider services) =>
        new(TestUsers.User(owner), fetcher, services);
}
