namespace TayOs.Agents;

public static class AgentsModule
{
    extension(ITayOsBuilder tayOs)
    {
        /// <summary>
        /// Registers agent runs: the <c>agents</c> schema, the run job and its admission, read tools for mail, calendar and
        /// news, the built-in catalog with the Daily Briefing, private agents, schedules, module workflows and the Core
        /// interfaces the Agent runs pane reads. Read tools use the Core mail, calendar and news interfaces when another
        /// module registers them; without one, that source is unavailable to runs.
        /// </summary>
        public ITayOsBuilder AddAgents()
        {
            if (tayOs.Builder.Services.Any(d => d.ServiceType == typeof(IAgentWorkflowEntryPoints)))
            {
                return tayOs;
            }
            tayOs.AddDbModelPlugin<AgentsModel>();
            tayOs.AddAgentRuns().AddAgentReadTools().AddDailyBriefing().AddAgentRunHistory().AddBuiltInAgents()
                .AddPrivateAgents().AddAgentScheduleList();
            tayOs.Builder.Services.TryAddScoped<IAgentWorkflowEntryPoints, AgentWorkflowEntryPoints>();
            return tayOs;
        }
    }
}
