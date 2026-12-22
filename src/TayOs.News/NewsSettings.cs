namespace TayOs.News;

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

internal static class NewsSettingsExtensions
{
    extension(IServiceCollection services)
    {
        /// <summary>Registers the owner-scoped News reads and settings that panes and agents use through Core.</summary>
        internal IServiceCollection AddNewsSettings()
        {
            if (services.Any(d => d.ServiceType == typeof(NewsSettingsMarker)))
            {
                return services;
            }
            services.AddSingleton<NewsSettingsMarker>();
            services.AddNewsFetching();
            NewsPublisherCatalog.AddNewsPublishers(services);
            services.TryAddScoped<NewsSubscriptionStore>();
            services.TryAddScoped<FeedSourceBinder>();
            services.TryAddScoped<NewsOpmlListStore>();
            services.TryAddScoped<INewsGroupedDigestStore, NewsGroupedDigestStore>();
            services.TryAddScoped<NewsPublisherStore>();
            services.TryAddScoped<INewsPublisherEntries>(sp => sp.GetRequiredService<NewsPublisherStore>());
            services.TryAddScoped<NewsPublisherCatalog>();
            services.TryAddScoped<INewsAgentFeeds>(sp => sp.GetRequiredService<NewsSubscriptionStore>());
            services.TryAddScoped<NewsPreferenceStore>();
            services.TryAddScoped<INewsSubscriptionStore, NewsSubscriptions>();
            services.TryAddScoped<INewsGroupedDigestReader, NewsGroupedDigestReader>();
            services.TryAddScoped<INewsPreferenceSettings, NewsPreferenceSettings>();
            services.TryAddScoped<INewsCredentialSettings, NewsCredentialSettings>();
            services.TryAddScoped<INewsPublisherSettings, NewsPublisherSettings>();
            return services;
        }
    }

    private sealed class NewsSettingsMarker;
}
