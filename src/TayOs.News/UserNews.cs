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
    internal NewsCredentialStore CredentialStore => field ??= Create<NewsCredentialStore>(user);
    internal FeedSourceBinder Binder => field ??= new(user, services.GetRequiredService<PublicHttpFetcher>(), services);
    internal NewsOpmlListStore OpmlLists => field ??= new(user.Data, Time, services.GetService<IOwnerChangePublisher>(),
        user.Features.Get<IJobStateStore>(), services.GetServices<IDbFeedStateCleanup>());
    internal NewsOpmlSync OpmlSync => field ??= new(OpmlLists, Binder);
    internal NewsRefreshStore RefreshStore => field ??= new(user.Data, Time, services.GetRequiredService<IOwnerChangePublisher>(),
        user.JobStates);
    internal NewsGroupedDigestStore DigestStore => field ??= new(user.Data, user.JobStates);
    internal NewsPublisherStore PublisherStore => field ??= Create<NewsPublisherStore>(user.Data);
    internal NewsPublisherCatalog PublisherCatalog => field ??= Create<NewsPublisherCatalog>(PublisherStore);

    public INewsSubscriptionStore Subscriptions => field ??= new NewsSubscriptions(SubscriptionStore, Binder, OpmlLists, user);
    public INewsCredentialReader Credentials => CredentialStore;
    public INewsCredentialSettings CredentialSettings => field ??= Create<NewsCredentialSettings>(CredentialStore, user);
    public INewsFeedValidator FeedValidator => Binder;
    public INewsSourceHelpers SourceHelpers => field ??= Create<NewsSourceHelpers>(Binder, SubscriptionStore, user);
    public INewsGroupedDigestReader GroupedDigest => field ??= new NewsGroupedDigestReader(DigestStore);
    public INewsPreferenceSettings Preferences => field ??= new NewsPreferenceSettings(Create<NewsPreferenceStore>(user.Data));
    public INewsPublisherSettings Publishers => field ??= new NewsPublisherSettings(PublisherCatalog, PublisherStore);

    internal static UserNews Of(ITayOsUser user) => user.Features.Get<UserNews>()
        ?? throw new InvalidOperationException("The user's News stores weren't added by the News module.");

    private TimeProvider Time => services.GetRequiredService<TimeProvider>();

    private T Create<T>(params object[] args) => ActivatorUtilities.CreateInstance<T>(services, args);
}
