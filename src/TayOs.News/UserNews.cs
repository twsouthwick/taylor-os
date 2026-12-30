namespace TayOs.News;

internal sealed class NewsUserLink : IFeatureProvider<IUserFeatureContext>
{
    public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        var user = context.Host;
        var news = new UserNews(user, context.Services);
        user.Features.Set(news);
        user.Features.Set<IUserNews>(news);
        user.SetAgentToolScope<AgentFeedResource>(() => new NewsAgentScope(news.SubscriptionStore, user));
        return next();
    }
}

/// <summary>Creates News stores on demand, using the opened user rather than the scope's current user.</summary>
internal sealed class UserNews(ITayOsUser user, IServiceProvider services) : IUserNews
{
    internal NewsSubscriptionStore SubscriptionStore => field ??= Create<NewsSubscriptionStore>(user.Data);
    internal INewsFeedStore FeedStore => field ??= ResolveStore<INewsFeedStore>();
    internal NewsCredentialStore CredentialStore => field ??= Create<NewsCredentialStore>(user);
    internal INewsFetchCredentials FetchCredentials => field ??= ResolveStore<INewsFetchCredentials>();
    internal FeedSourceBinder Binder => field ??= new(user, services.GetRequiredService<PublicHttpFetcher>(), services);
    internal NewsOpmlListStore OpmlLists => field ??= new(user.Data, Time, services.GetService<IOwnerChangePublisher>(),
        () => user.Features.Get<IJobStateStore>(), services.GetServices<IDbFeedStateCleanup>());
    internal INewsOpmlListStore OpmlListStore => field ??= ResolveStore<INewsOpmlListStore>();
    internal NewsOpmlSync OpmlSync => field ??= new(ResolveStore<INewsOpmlSyncStore>(), Binder);
    internal NewsRefreshStore DbRefreshStore => field ??= new(user, user.Data, Time, services.GetRequiredService<IOwnerChangePublisher>(),
        user.JobStates);
    internal INewsRefreshStore RefreshStore => field ??= ResolveStore<INewsRefreshStore>();
    internal NewsGroupedDigestStore DbDigestStore => field ??= new(user.Data, user.JobStates);
    internal INewsGroupedDigestStore DigestStore => field ??= ResolveStore<INewsGroupedDigestStore>();
    internal NewsPublisherStore PublisherStore => field ??= Create<NewsPublisherStore>(user.Data);
    internal INewsPublisherEntries PublisherEntries => field ??= ResolveStore<INewsPublisherEntries>();
    internal NewsPublisherCatalog PublisherCatalog => field ??= Create<NewsPublisherCatalog>(PublisherEntries);

    public INewsSubscriptionStore Subscriptions => field ??= new NewsSubscriptions(FeedStore, Binder, OpmlListStore, user);
    public INewsCredentialReader Credentials => FetchCredentials;
    public INewsCredentialSettings CredentialSettings => field ??= new NewsCredentialSettings(FetchCredentials,
        () => CredentialStore, services.GetRequiredService<NewsFetchCancellation>(), user);
    public INewsFeedValidator FeedValidator => Binder;
    public INewsSourceHelpers SourceHelpers => field ??= Create<NewsSourceHelpers>(Binder, FeedStore, user);
    public INewsGroupedDigestReader GroupedDigest => field ??= new NewsGroupedDigestReader(DigestStore);
    public INewsPreferenceSettings Preferences => field ??= new NewsPreferenceSettings(Create<NewsPreferenceStore>(user.Data));
    public INewsPublisherSettings Publishers => field ??= new NewsPublisherSettings(PublisherCatalog, PublisherEntries);

    internal static UserNews Of(ITayOsUser user) => user.Features.Get<UserNews>()
        ?? throw new InvalidOperationException("The user's News stores weren't added by the News module.");

    private TimeProvider Time => services.GetRequiredService<TimeProvider>();

    private T Create<T>(params object[] args) => ActivatorUtilities.CreateInstance<T>(services, args);

    // An override can supply a test store; the default receives the opened owner explicitly, never from DI.
    private T ResolveStore<T>() where T : class =>
        services.GetService<T>() ?? services.GetRequiredService<Func<ITayOsUser, T>>()(user);
}

internal static class NewsUserRegistration
{
    extension(ITayOsBuilder builder)
    {
        /// <summary>Adds the News owner link and the default owner-scoped source stores.</summary>
        internal ITayOsBuilder AddNewsUser()
        {
            var services = builder.Builder.Services;
            services.TryAddSingleton<Func<ITayOsUser, INewsFeedStore>>(_ => user => UserNews.Of(user).SubscriptionStore);
            services.TryAddSingleton<Func<ITayOsUser, INewsOpmlListStore>>(_ => user => UserNews.Of(user).OpmlLists);
            services.TryAddSingleton<Func<ITayOsUser, INewsOpmlSyncStore>>(_ => user => UserNews.Of(user).OpmlLists);
            services.TryAddSingleton<Func<ITayOsUser, INewsFetchCredentials>>(_ => user => UserNews.Of(user).CredentialStore);
            services.TryAddSingleton<Func<ITayOsUser, INewsPublisherEntries>>(_ => user => UserNews.Of(user).PublisherStore);
            services.TryAddSingleton<Func<ITayOsUser, INewsRefreshStore>>(_ => user => UserNews.Of(user).DbRefreshStore);
            services.TryAddSingleton<Func<ITayOsUser, INewsGroupedDigestStore>>(_ => user => UserNews.Of(user).DbDigestStore);
            return builder.AddFeatureProvider<IUserFeatureContext, NewsUserLink>();
        }
    }
}
