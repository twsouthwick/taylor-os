using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Models;
using TayOs.Services;
using TayOs.Services.AgentRuns;

namespace TayOs.Components.Panes.News;

internal static class NewsPaneInputs
{
    internal static IServiceCollection AddNewsPaneInputs(this IServiceCollection services)
    {
        services.TryAddScoped<INewsDigestRuns, NewsDigestRuns>();
        return services;
    }
}

internal sealed class NewsDigestRuns(AgentRunService runs, BuiltInAgentCatalog catalog, AgentWorkflows workflows)
    : INewsDigestRuns
{
    public async Task<NewsDigestStart> StartAsync(CancellationToken ct)
    {
        if (workflows.ForKind(NewsJobKinds.DigestNews) is not { } workflow)
        {
            return new(null, "The News digest isn't available on this Taylor OS server.");
        }
        try
        {
            var definition = catalog.Snapshot(workflow.Definition.Id, workflow.Definition.Version, []);
            return new(await runs.QueueAsync(Guid.NewGuid().ToString("N"), definition, AgentRunTrigger.EntryPoint,
                allowHostedInference: true, ct), null);
        }
        catch (JobFailedException error)
        {
            return new(null, error.UserMessage);
        }
    }
}
