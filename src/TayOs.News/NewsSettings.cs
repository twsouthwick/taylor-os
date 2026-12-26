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
        /// <summary>Registers the News fetching and publisher catalog that the user's News reads and settings use.</summary>
        internal IServiceCollection AddNewsSettings()
        {
            if (services.Any(d => d.ServiceType == typeof(NewsSettingsMarker)))
            {
                return services;
            }
            services.AddSingleton<NewsSettingsMarker>();
            services.AddNewsFetching();
            NewsPublisherCatalog.AddNewsPublishers(services);
            return services;
        }
    }

    private sealed class NewsSettingsMarker;
}
