using TayOs.Services.Agents;

namespace TayOs.Components.Panes.AgentRuns;

internal static class AgentRunsPaneInputs
{
    internal static IServiceCollection AddAgentRunsPaneInputs(this IServiceCollection services) =>
        services.Any(service => !service.IsKeyedService && service.ServiceType == typeof(IAgentRunHistory))
            ? services.AddPaneView<AgentRunsPaneView>()
            : services;
}
