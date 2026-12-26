using TayOs.Services.Agents;

namespace TayOs.Components.Panes.AgentRuns;

internal static class AgentRunsPaneInputs
{
    internal static IServiceCollection AddAgentRunsPaneInputs(this IServiceCollection services) =>
        services.HasJob(AgentJobKinds.Run)
            ? services.AddPaneView<AgentRunsPaneView>()
            : services;
}
