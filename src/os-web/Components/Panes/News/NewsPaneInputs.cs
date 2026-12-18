using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using TayOs.Data;
using TayOs.Services.News;

namespace TayOs.Components.Panes.News;

internal static class NewsPaneInputs
{
    internal static IServiceCollection AddNewsPaneInputs(this IServiceCollection services)
    {
        services.TryAddSingleton<NewsSubscriptionStore>();
        services.TryAddSingleton<NewsOpmlListStore>();
        services.TryAddSingleton<NewsCredentialStore>();
        services.TryAddSingleton<INewsFetchCredentials>(sp => sp.GetRequiredService<NewsCredentialStore>());
        services.TryAddSingleton<NewsFetchCancellation>();
        services.TryAddSingleton<NewsPublisherSessionStore>();
        services.TryAddSingleton<INewsPublisherSessions>(sp => sp.GetRequiredService<NewsPublisherSessionStore>());
        services.TryAddSingleton<INewsPublisherSessionSettings>(sp => sp.GetRequiredService<NewsPublisherSessionStore>());
        services.AddOptions<NewsPublishersOptions>();
        services.TryAddSingleton<NewsPublisherCatalog>();
        if (!services.Any(service => service.ServiceType == typeof(INewsBrowserWorker)))
        {
            NewsBrowserClient.AddNewsBrowser(services);
        }
        services.TryAddSingleton<INewsPublisherSignIn, NewsPublisherSignIn>();
        services.AddOptions<InternalFeedsOptions>().BindConfiguration("News")
            .Validate(InternalFeeds.IsValid, "News:InternalFeeds requires an owner ID, a unique feed hostname URL without a query, and a private LAN address.")
            .ValidateOnStart();
        services.TryAddSingleton(sp => new InternalFeeds(sp.GetRequiredService<IOptions<InternalFeedsOptions>>().Value));
        services.TryAddSingleton(sp => new PublicHttpFetcher(new HttpClient(PublicHttpFetcher.CreateHandler()),
            sp.GetRequiredService<TimeProvider>(), internalFeeds: sp.GetRequiredService<InternalFeeds>()));
        services.TryAddScoped<INewsSubscriptionStore, NewsSubscriptions>();
        services.TryAddScoped<INewsCredentialSettings, NewsCredentialSettings>();
        return services;
    }
}
