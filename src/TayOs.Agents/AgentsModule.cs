namespace TayOs.Agents;

public static class AgentsModule
{
    private sealed class Registration;

    extension(ITayOsBuilder tayOs)
    {
        /// <summary>
        /// Registers agent runs: the <c>agents</c> schema, the run job and its admission, the built-in catalog with
        /// Daily Briefing, private agents, schedules, module workflows and the Core interfaces the Agent runs pane reads.
        /// </summary>
        public ITayOsBuilder AddAgents()
        {
            var services = tayOs.Builder.Services;
            if (services.Any(d => d.ServiceType == typeof(Registration)))
            {
                return tayOs;
            }
            services.TryAddSingleton<Registration>();
            tayOs.AddDbModelPlugin<AgentsModel>();
            tayOs.AddAgentRuns().AddDailyBriefing();
            tayOs.AddUserPresence<OwnerAgentWork, OwnerAgentWorkLink>();
            return tayOs;
        }
    }
}
