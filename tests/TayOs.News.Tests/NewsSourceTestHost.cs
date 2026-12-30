using System.Net;
using NSubstitute;
using TayOs.Data;
using TayOs.Plugins;
using TayOs.Provider.Rss;
using TayOs.Services;
using TayOs.Services.News;
using TayOs.Testing.Fakes;

namespace TayOs.News.Tests;

/// <summary>
/// News composed through <c>AddNews()</c> and RSS on <see cref="TayOsTestHost"/>, with in-memory source stores and
/// scripted HTTP. Each owner opened here gets its own stores.
/// </summary>
internal sealed class NewsSourceTestHost : IAsyncDisposable
{
    public const string FeedUrl = "https://feeds.example/feed.xml";

    public const string RssFixture = """
        <rss version="2.0"><channel><title>Synthetic feed</title><link>https://publisher.example/</link><description>Fixture</description></channel></rss>
        """;

    private readonly Dictionary<Guid, Owner> _owners = [];

    public NewsSourceTestHost(Func<HttpRequestMessage, HttpResponseMessage>? respond = null,
        Action<ITayOsBuilder>? configure = null)
    {
        respond ??= _ => Rss();
        Http = new(request => request.RequestUri!.AbsolutePath == "/robots.txt"
            ? new HttpResponseMessage(HttpStatusCode.NotFound) : respond(request));
        Host = new TayOsTestHost()
            .With<TimeProvider>(TimeProvider.System)
            .With<INewsPublisherEntries>(new InMemoryNewsPublisherEntries())
            .With<IUserProviders>(AllProvidersEnabled())
            // RSS keeps its own conditional-request state in owner data; these tests never read a followed feed.
            .With<IUserData>(Substitute.For<IUserData>());
        Host.Configure(tayOs =>
        {
            // AddNews adds its database stores only if no per-owner store is registered first.
            var services = tayOs.Builder.Services;
            services.AddSingleton<Func<ITayOsUser, INewsFeedStore>>(_ => user => _owners[user.Id].Feeds);
            services.AddSingleton<Func<ITayOsUser, INewsOpmlListStore>>(_ => user => _owners[user.Id].Lists);
            services.AddSingleton<Func<ITayOsUser, INewsFetchCredentials>>(_ => user => _owners[user.Id].Credentials);
            tayOs.AddRss();
#pragma warning disable CS0436
            // This project still compiles News's source and also gets TayOs.News.dll through os-web, so call it on the type.
            NewsModule.AddNews(tayOs);
#pragma warning restore CS0436
            // News's public fetcher uses this named client; scripted responses replace its network handler.
            services.AddHttpClient("news-public").ConfigurePrimaryHttpMessageHandler(() => Http);
            configure?.Invoke(tayOs);
        });
    }

    public TayOsTestHost Host { get; }

    public ScriptedHttpHandler Http { get; }

    public static HttpResponseMessage Rss(string document = RssFixture) => new(HttpStatusCode.OK) { Content = new StringContent(document) };

    /// <summary>Opens a new owner with in-memory stores, after <paramref name="seed"/> adds what it already follows.</summary>
    public async Task<(TayOsTestHost.OpenedUser User, Owner Stores)> OpenAsync(Action<Owner>? seed = null)
    {
        var id = Guid.NewGuid();
        var feeds = new InMemoryNewsFeedStore(id, Host.Changes);
        var stores = new Owner(feeds, new InMemoryNewsOpmlListStore(id, Host.Changes, feeds), new InMemoryNewsFetchCredentials());
        _owners[id] = stores;
        seed?.Invoke(stores);
        return (await Host.OpenUserAsync(id), stores);
    }

    public ValueTask DisposeAsync()
    {
        Http.Dispose();
        return Host.DisposeAsync();
    }

    private static IUserProviders AllProvidersEnabled()
    {
        var providers = Substitute.For<IUserProviders>();
        providers.IsEnabledAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(true);
        return providers;
    }

    public sealed record Owner(InMemoryNewsFeedStore Feeds, InMemoryNewsOpmlListStore Lists, InMemoryNewsFetchCredentials Credentials);
}
