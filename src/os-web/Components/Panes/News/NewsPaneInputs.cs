using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Services;
using TayOs.Services.Agents;
using TayOs.Services.News;
using TayOs.Models;

namespace TayOs.Components.Panes.News;

internal static class NewsPaneInputs
{
    internal static IServiceCollection AddNewsPaneInputs(this IServiceCollection services)
    {
        if (!services.HasJob(NewsJobKinds.RefreshNews))
            return services;
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IProviderGroup, NewsSourcesSection.Group>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IConnectionGroup, NewsConnections>());
        return services.AddSettingsSection<NewsSourcesSection>().AddPaneView<NewsPaneView>();
    }

    internal sealed class Link : IFeatureProvider<IUserFeatureContext>
    {
        public async ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            await next();
            NewsDigestRuns.Attach(context.Host);
        }
    }
}

internal sealed class NewsDigestRuns(ITayOsUser user) : INewsDigestRuns
{
    internal static void Attach(ITayOsUser user)
    {
        if (user.Features.Get<IUserNews>() is not null)
            user.Features.Set<INewsDigestRuns>(new NewsDigestRuns(user));
    }

    public async Task<NewsDigestStart> StartAsync(CancellationToken ct)
    {
        var start = user.Features.Get<IAgentWorkflowEntryPoints>() is { } workflows
            ? await workflows.StartAsync(NewsJobKinds.DigestNews, ct) : null;
        return start is null ? new(null, "The News digest isn't available on this Taylor OS server.") : new(start.Job, start.Error);
    }
}
