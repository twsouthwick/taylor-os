namespace TayOs.Agents;

/// <summary>Starts a module's agent workflow from its entry point, as a built-in agent run with no selected sources.</summary>
internal sealed class AgentWorkflowEntryPoints(AgentRunService runs, BuiltInAgentCatalog catalog, AgentWorkflows workflows)
    : IAgentWorkflowEntryPoints
{
    public async Task<AgentWorkflowStart?> StartAsync(JobKind kind, CancellationToken ct)
    {
        if (workflows.ForKind(kind) is not { } workflow)
        {
            return null;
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
