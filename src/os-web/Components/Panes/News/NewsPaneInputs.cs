using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Services.Agents;
using TayOs.Services.News;
using TayOs.Models;

namespace TayOs.Components.Panes.News;

internal static class NewsPaneInputs
{
    internal static IServiceCollection AddNewsPaneInputs(this IServiceCollection services)
    {
        if (!services.Any(service => !service.IsKeyedService && service.ServiceType == typeof(INewsSubscriptionStore)))
            return services.AddPaneView<NewsSetupUnavailableView>();
        services.TryAddScoped<INewsDigestRuns, NewsDigestRuns>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ITodaySetupSource, NewsTodaySetup>());
        return services.AddPaneView<NewsPaneView>();
    }
}

internal sealed class NewsDigestRuns(IServiceProvider services) : INewsDigestRuns
{
    public async Task<NewsDigestStart> StartAsync(CancellationToken ct)
    {
        var start = services.GetService<IAgentWorkflowEntryPoints>() is { } workflows
            ? await workflows.StartAsync(NewsJobKinds.DigestNews, ct) : null;
        return start is null ? new(null, "The News digest isn't available on this Taylor OS server.") : new(start.Job, start.Error);
    }
}
