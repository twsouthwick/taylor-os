using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Models;
using TayOs.Services;
using TayOs.Services.Agents;

namespace TayOs.Components.Panes.AgentRuns;

internal static class AgentRunsPaneInputs
{
    internal static IServiceCollection AddAgentRunsPaneInputs(this IServiceCollection services)
    {
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IConnectionGroup, AssistanceConnections>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAssistanceUsage, ScheduledAgentUsage>());
        return services.HasJob(AgentJobKinds.Run)
            ? services.AddPaneView<AgentRunsPaneView>()
            : services;
    }
    internal sealed class AssistanceConnections(IEnumerable<IAssistanceUsage> usage) : ServiceConnectionGroup
    {
        public override string Id => "assistance";
        public override string Title => "AI and assistance";
        public override string Icon => "✦";
        public override bool ClaimsService(IntegrationProvider provider) => provider.Capabilities.Any(capability =>
            capability == typeof(IChatClient) || typeof(IEmbeddingGenerator).IsAssignableFrom(capability));
        public override IReadOnlyList<ChangeTopic> ServiceAttentionTopics { get; } =
            [.. usage.SelectMany(source => source.ChangeTopics).Distinct()];

        public override async Task<ConnectionAttention?> ReadServiceAttentionAsync(ITayOsUser user, IntegrationProviderChoice choice,
            CancellationToken ct)
        {
            if (!choice.PreviouslyEnabled)
                return null;

            var reasons = new List<string>();
            foreach (var source in usage)
                if (await source.ReadReasonAsync(user, choice.Provider, ct) is { } reason)
                    reasons.Add(reason);
            return reasons.Count == 0 ? null :
                new(choice.Configured ? "Off" : "Not configured on this server", string.Join(" ", reasons));
        }
    }

    private sealed class ScheduledAgentUsage : IAssistanceUsage
    {
        public IReadOnlyList<ChangeTopic> ChangeTopics => [ChangeTopic.AgentSchedules];

        public async Task<string?> ReadReasonAsync(ITayOsUser user, IntegrationProvider provider, CancellationToken ct) =>
            provider.Capabilities.Contains(typeof(IChatClient)) &&
            user.Features.Get<IUserAgents>() is { } agents &&
            (await agents.Schedules.LoadAsync(ct)).Schedules.Any(schedule => schedule.Enabled)
                ? "Enabled agent schedules need this service." : null;
    }
}
