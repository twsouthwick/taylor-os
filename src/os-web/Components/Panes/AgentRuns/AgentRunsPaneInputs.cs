using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Services;
using TayOs.Services.Agents;

namespace TayOs.Components.Panes.AgentRuns;

internal static class AgentRunsPaneInputs
{
    internal static IServiceCollection AddAgentRunsPaneInputs(this IServiceCollection services)
    {
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IConnectionGroup, AssistanceConnections>());
        return services.HasJob(AgentJobKinds.Run)
            ? services.AddPaneView<AgentRunsPaneView>()
            : services;
    }

    internal sealed class AssistanceConnections : ServiceConnectionGroup
    {
        public override string Id => "assistance";
        public override string Title => "AI and assistance";
        public override string Icon => "✦";
        public override bool ClaimsService(IntegrationProvider provider) => provider.Capabilities.Any(capability =>
            capability == typeof(IChatClient) || typeof(IEmbeddingGenerator).IsAssignableFrom(capability));
    }
}
