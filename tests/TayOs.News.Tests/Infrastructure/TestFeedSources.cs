using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Primitives;
using NSubstitute;
using TayOs.Data;
using TayOs.News;
using TayOs.Provider.Rss;
using TayOs.Plugins;
using TayOs.Services.News;

namespace TayOs.Tests.Infrastructure;

internal static class TestFeedSources
{
    /// <summary>News's feed links, with the RSS provider unless <paramref name="rss"/> is false.</summary>
    internal static ServiceProvider Services(bool rss = true)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        if (rss)
        {
            builder.TayOs.AddRss();
        }
        builder.TayOs.AddNewsFeedSources();
        return builder.Services.BuildServiceProvider();
    }

    /// <summary>Registers RSS, News's feed links and the user host, so user scopes add the owner's sources to the user.</summary>
    internal static void Register(IServiceCollection services, Action<ITayOsBuilder>? configure = null)
    {
        var builder = Substitute.For<IHostApplicationBuilder>();
        builder.Services.Returns(services);
        builder.Properties.Returns(new Dictionary<object, object>());
        builder.TayOs.AddRss().AddNewsModel().AddNewsFeedSources().AllowFakeProviders();
        configure?.Invoke(builder.TayOs);
        services.AddTayOsUserHost();
    }

    internal static FeedSourceBinder Binder(Guid owner, PublicHttpFetcher fetcher, IServiceProvider services)
    {
        var user = TestUsers.Features(owner);
        user.Features.Set<IUserData>(Substitute.For<IUserData>());
        return new(user, fetcher, services);
    }

    internal static ValueTask<IOpenTayOsUser> OpenNewsUserAsync(this IServiceProvider services, Guid owner) =>
        services.GetRequiredService<TayOsUsers>().OpenAsync(TestUsers.Identity(owner));

    /// <summary>Keys a source bound without stored provider state under a followed source's <paramref name="id"/>.</summary>
    internal static IFeedSource As(Guid id, IFeedSource source) => new KeyedSource(id, source);

    private sealed record KeyedSource(Guid Id, IFeedSource Source) : IFeedSource
    {
        public FeedSourceKind Kind => Source.Kind;
        public Uri Url => Source.Url;
        public string Title => Source.Title;
        public IFeatureCollection Features => Source.Features;
        public IChangeToken ChangeToken => Source.ChangeToken;
    }
}
