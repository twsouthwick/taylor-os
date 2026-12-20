using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Services.AgentRuns;
using TayOs.Services.News;

namespace TayOs.Components.Panes.News;

internal static class NewsPaneInputs
{
    internal static IServiceCollection AddNewsPaneInputs(this IServiceCollection services)
    {
        services.AddNewsFetching();
        services.TryAddScoped<NewsSubscriptionStore>();
        services.TryAddScoped<FeedSourceBinder>();
        services.TryAddScoped<INewsGroupedDigestStore, NewsGroupedDigestStore>();
        services.TryAddScoped<NewsOpmlListStore>();
        services.TryAddScoped<NewsPreferenceStore>();
        services.AddOptions<NewsPublishersOptions>();
        services.TryAddScoped<NewsPublisherStore>();
        services.TryAddScoped<INewsPublisherEntries>(sp => sp.GetRequiredService<NewsPublisherStore>());
        services.TryAddScoped<NewsPublisherCatalog>();
        services.TryAddScoped<INewsPublisherSettings, NewsPublisherSettings>();
        services.TryAddScoped<INewsSubscriptionStore, NewsSubscriptions>();
        services.TryAddScoped<INewsGroupedDigestReader, NewsGroupedDigestReader>();
        services.TryAddScoped<INewsDigestRuns, NewsDigestRuns>();
        services.TryAddScoped<INewsPreferenceSettings, NewsPreferenceSettings>();
        services.TryAddScoped<INewsCredentialSettings, NewsCredentialSettings>();
        return services;
    }
}

internal sealed class NewsDigestRuns(AgentRunService runs, BuiltInAgentCatalog catalog) : INewsDigestRuns
{
    public async Task<NewsDigestStart> StartAsync(CancellationToken ct)
    {
        try
        {
            var definition = catalog.Snapshot(NewsDigestAgent.Id, NewsDigestAgent.Version, []);
            return new(await runs.QueueAsync(Guid.NewGuid().ToString("N"), definition, AgentRunTrigger.EntryPoint,
                allowHostedInference: true, ct), null);
        }
        catch (JobFailedException error)
        {
            return new(null, error.UserMessage);
        }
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
