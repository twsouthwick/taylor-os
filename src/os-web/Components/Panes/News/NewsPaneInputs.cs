using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services.News;

namespace TayOs.Components.Panes.News;

internal static class NewsPaneInputs
{
    internal static IServiceCollection AddNewsPaneInputs(this IServiceCollection services)
    {
        services.TryAddScoped<NewsSubscriptionStore>();
        services.TryAddScoped<FeedSourceBinder>();
        services.TryAddScoped<INewsGroupedDigestStore, NewsGroupedDigestStore>();
        services.TryAddScoped<NewsOpmlListStore>();
        services.TryAddScoped<NewsPreferenceStore>();
        services.TryAddScoped<NewsCredentialStore>();
        services.TryAddScoped<INewsFetchCredentials>(sp => sp.GetRequiredService<NewsCredentialStore>());
        services.TryAddSingleton<NewsFetchCancellation>();
        services.TryAddScoped<NewsPublisherSessionStore>();
        services.TryAddScoped<INewsPublisherSessions>(sp => sp.GetRequiredService<NewsPublisherSessionStore>());
        services.TryAddScoped<INewsPublisherSessionSettings>(sp => sp.GetRequiredService<NewsPublisherSessionStore>());
        services.AddOptions<NewsPublishersOptions>();
        services.TryAddScoped<NewsPublisherStore>();
        services.TryAddScoped<INewsPublisherEntries>(sp => sp.GetRequiredService<NewsPublisherStore>());
        services.TryAddScoped<NewsPublisherCatalog>();
        if (!services.Any(service => service.ServiceType == typeof(INewsBrowserWorker)))
        {
            NewsBrowserClient.AddNewsBrowser(services);
        }
        services.TryAddSingleton<NewsPublisherSignInAttempts>();
        services.TryAddScoped<INewsPublisherSignIn, NewsPublisherSignIn>();
        services.AddOptions<InternalFeedsOptions>().BindConfiguration("News")
            .Validate(InternalFeeds.IsValid, "News:InternalFeeds requires an owner ID, a unique feed hostname URL without a query, and a private LAN address.")
            .ValidateOnStart();
        services.TryAddSingleton(sp => new InternalFeeds(sp.GetRequiredService<IOptions<InternalFeedsOptions>>().Value));
        services.AddHttpClient(PublicHttpFetcher.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(PublicHttpFetcher.CreateHandler)
            // The singleton fetcher holds this client; its sockets rotate via PooledConnectionLifetime.
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan)
            .RemoveAllLoggers();
        services.TryAddSingleton(sp => new PublicHttpFetcher(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient(PublicHttpFetcher.HttpClientName),
            sp.GetRequiredService<TimeProvider>(), internalFeeds: sp.GetRequiredService<InternalFeeds>()));
        services.TryAddScoped<INewsSubscriptionStore, NewsSubscriptions>();
        services.TryAddScoped<INewsGroupedDigestReader, NewsGroupedDigestReader>();
        services.TryAddScoped<INewsPreferenceSettings, NewsPreferenceSettings>();
        services.TryAddScoped<INewsCredentialSettings, NewsCredentialSettings>();
        return services;
    }
}

internal sealed class NewsGroupedDigestReader(INewsGroupedDigestStore store) : INewsGroupedDigestReader
{
    public Task<NewsGroupedDigest?> ReadLatestAsync(CancellationToken ct) => store.ReadLatestAsync(ct);
}

internal sealed class NewsPreferenceSettings(NewsPreferenceStore store) : INewsPreferenceSettings
{
    public async Task<IReadOnlyList<NewsPreference>> ListAsync(CancellationToken ct) => await store.ListAsync(ct);

    public Task<bool> SetAsync(NewsPreferenceKind kind, string value, NewsPreferenceWeight? weight,
        CancellationToken ct) => store.SetAsync(kind, value, weight, ct);

    public Task ResetAsync(CancellationToken ct) => store.ResetAsync(ct);
}
