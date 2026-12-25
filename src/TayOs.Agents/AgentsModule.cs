namespace TayOs.Agents;

public static class AgentsModule
{
    extension(ITayOsBuilder tayOs)
    {
        /// <summary>
        /// Registers agent runs: the <c>agents</c> schema, the run job and its admission, the built-in catalog with
        /// Daily Briefing, private agents, schedules, module workflows and the Core interfaces the Agent runs pane reads.
        /// </summary>
        public ITayOsBuilder AddAgents()
        {
            if (tayOs.Builder.Services.Any(d => d.ServiceType == typeof(IAgentWorkflowEntryPoints)))
            {
                return tayOs;
            }
            tayOs.AddDbModelPlugin<AgentsModel>();
            tayOs.AddAgentRuns().AddDailyBriefing().AddAgentRunHistory().AddBuiltInAgents()
                .AddPrivateAgents().AddAgentScheduleList();
            tayOs.AddUserPresence<OwnerAgentWork, OwnerAgentWorkLink>();
            tayOs.Builder.Services.TryAddScoped<IAgentWorkflowEntryPoints, AgentWorkflowEntryPoints>();
            return tayOs;
        }
    }
}
