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
        /// <summary>Registers the owner-scoped News reads and settings that panes use through Core.</summary>
        internal IServiceCollection AddNewsSettings()
        {
            if (services.Any(d => d.ServiceType == typeof(NewsSettingsMarker)))
            {
                return services;
            }
            services.AddSingleton<NewsSettingsMarker>();
            services.AddNewsFetching();
            NewsPublisherCatalog.AddNewsPublishers(services);
            services.TryAddScoped<INewsSubscriptionStore, ScopedNewsSubscriptions>();
            services.TryAddScoped<INewsGroupedDigestReader, ScopedNewsDigest>();
            services.TryAddScoped<INewsPreferenceSettings, ScopedNewsPreferences>();
            services.TryAddScoped(sp => sp.GetRequiredService<ITayOsUser>().News.SourceHelpers);
            services.TryAddScoped(sp => sp.GetRequiredService<ITayOsUser>().News.CredentialSettings);
            services.TryAddScoped(sp => sp.GetRequiredService<ITayOsUser>().News.Publishers);
            return services;
        }
    }

    private sealed class NewsSettingsMarker;
}

/// <summary>Forwards on use so the host can construct its inputs before it opens the user.</summary>
internal sealed class ScopedNewsSubscriptions(IServiceProvider services) : INewsSubscriptionStore
{
    private INewsSubscriptionStore Store => services.GetRequiredService<ITayOsUser>().News.Subscriptions;

    public Task<IReadOnlyList<NewsSubscriptionView>> ListAsync(CancellationToken ct) => Store.ListAsync(ct);
    public Task<bool> HasSourcesAsync(CancellationToken ct) => Store.HasSourcesAsync(ct);
    public Task<IReadOnlyList<NewsDigestEntry>> ReadDigestAsync(CancellationToken ct) => Store.ReadDigestAsync(ct);
    public Task<bool> AddAsync(string url, CancellationToken ct) => Store.AddAsync(url, ct);
    public Task<NewsImportPreview> PreviewAsync(Stream opml, CancellationToken ct) => Store.PreviewAsync(opml, ct);
    public Task<int> ConfirmAsync(NewsImportPreview preview, CancellationToken ct) => Store.ConfirmAsync(preview, ct);
    public Task<NewsEditResult> EditAsync(Guid id, uint version, string title, string? group, bool paused, CancellationToken ct) =>
        Store.EditAsync(id, version, title, group, paused, ct);
    public Task<bool> RemoveAsync(Guid id, CancellationToken ct) => Store.RemoveAsync(id, ct);
    public Task<IReadOnlyList<NewsOpmlListView>> ListOpmlAsync(CancellationToken ct) => Store.ListOpmlAsync(ct);
    public Task<bool> FollowOpmlAsync(string url, CancellationToken ct) => Store.FollowOpmlAsync(url, ct);
    public Task<bool> UnfollowOpmlAsync(Guid id, CancellationToken ct) => Store.UnfollowOpmlAsync(id, ct);
}

internal sealed class ScopedNewsDigest(IServiceProvider services) : INewsGroupedDigestReader
{
    public Task<NewsGroupedDigest?> ReadLatestAsync(CancellationToken ct) =>
        services.GetRequiredService<ITayOsUser>().News.GroupedDigest.ReadLatestAsync(ct);
}

internal sealed class ScopedNewsPreferences(IServiceProvider services) : INewsPreferenceSettings
{
    private INewsPreferenceSettings Settings => services.GetRequiredService<ITayOsUser>().News.Preferences;

    public Task<IReadOnlyList<NewsPreference>> ListAsync(CancellationToken ct) => Settings.ListAsync(ct);
    public Task<bool> SetAsync(NewsPreferenceKind kind, string value, NewsPreferenceWeight? weight, CancellationToken ct) =>
        Settings.SetAsync(kind, value, weight, ct);
    public Task ResetAsync(CancellationToken ct) => Settings.ResetAsync(ct);
}
