using TayOs.Services;
using TayOs.Services.Agents;
using TayOs.Services.News;
using TayOs.Models;

namespace TayOs.Components.Panes.News;

internal static class NewsPaneInputs
{
    internal static IServiceCollection AddNewsPaneInputs(this IServiceCollection services)
    {
        if (!services.Any(service => !service.IsKeyedService && service.ServiceType == typeof(INewsSubscriptionStore)))
            return services;
        return services.AddSettingsSection<NewsSourcesSection>().AddPaneView<NewsPaneView>();
    }

    internal sealed class Link : IFeatureProvider<IUserFeatureContext>
    {
        public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            NewsDigestRuns.Attach(context.Host, context.Services);
            return next();
        }
    }
}

internal sealed class NewsDigestRuns(IServiceProvider services) : INewsDigestRuns
{
    internal static void Attach(ITayOsUser user, IServiceProvider services)
    {
        if (services.GetRequiredService<IServiceProviderIsService>().IsService(typeof(INewsSubscriptionStore)))
            user.Features.Set<INewsDigestRuns>(new NewsDigestRuns(services));
    }

    public async Task<NewsDigestStart> StartAsync(CancellationToken ct)
    {
        var start = services.GetService<IAgentWorkflowEntryPoints>() is { } workflows
            ? await workflows.StartAsync(NewsJobKinds.DigestNews, ct) : null;
        return start is null ? new(null, "The News digest isn't available on this Taylor OS server.") : new(start.Job, start.Error);
    }
}
