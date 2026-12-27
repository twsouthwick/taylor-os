using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Services;
using TayOs.Services.Agents;

namespace TayOs.Components.Panes.AgentRuns;

internal static class AgentRunsPaneInputs
{
    internal static IServiceCollection AddAgentRunsPaneInputs(this IServiceCollection services)
    {
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IProviderGroup, ProviderGroup>());
        return services.HasJob(AgentJobKinds.Run)
            ? services.AddPaneView<AgentRunsPaneView>()
            : services;
    }

    private sealed class ProviderGroup : IProviderGroup
    {
        public string Id => "assistance";
        public string Title => "AI and assistance";
        public string Description => "Use AI for agent runs, summaries, and search.";
        public bool Claims(IntegrationProvider provider) => provider.Capabilities.Any(capability =>
            capability == typeof(IChatClient) || typeof(IEmbeddingGenerator).IsAssignableFrom(capability));
    }
}
