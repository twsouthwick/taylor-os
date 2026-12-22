using System.Text.Json;
using Microsoft.Extensions.Options;
using TayOs.Data;
using TayOs.Models;
using TayOs.Plugins;

namespace TayOs.Services.AgentRuns;

/// <summary>The module agent workflows registered with <c>AddAgentWorkflow</c>.</summary>
internal sealed class AgentWorkflows(IEnumerable<AgentWorkflow> workflows)
{
    private readonly AgentWorkflow[] all = [.. workflows];

    /// <summary>The workflow whose built-in agent <paramref name="definition"/> is, if any.</summary>
    internal AgentWorkflow? Find(AgentDefinitionSnapshot definition) => definition.BuiltInTitle is null ? null
        : all.FirstOrDefault(workflow => workflow.Matches(definition.Id, definition.Revision));

    internal AgentWorkflow? Find(string id) => all.FirstOrDefault(workflow => workflow.Definition.Id == id);

    internal AgentWorkflow? ForKind(JobKind kind) => all.FirstOrDefault(workflow => workflow.Kind == kind);

    /// <summary>The job kinds that run agents: general agent runs and every registered workflow's kind.</summary>
    internal JobKind[] RunKinds { get; } = [AgentRunService.Kind, .. workflows.Select(workflow => workflow.Kind).Distinct()];
}

/// <summary>Admits and runs module workflows with agent runs' approval, hosted-inference and deadline checks.</summary>
internal sealed class AgentWorkflowRuns(AgentRunAdmission admission, IOptionsMonitor<AgentRunOptions> options,
    IServiceProvider services) : IAgentWorkflowRuns
{
    public async Task<JobAdmissionDecision> AdmitAsync(AgentWorkflow workflow, TabWorkRequest request, TayOsDbContextBase db,
        CancellationToken ct)
    {
        if (!options.CurrentValue.AllowHostedInference)
        {
            throw AgentRunJobHandler.InferenceDisabled();
        }
        var input = AgentRunAdmission.Read(request);
        var decision = await admission.AdmitAsync(request, input, workflow.Kind, db, ct);
        return decision with
        {
            // Legacy workers expect a JSON object. A bare snapshot reference cannot be mistaken for an unprotected request.
            Payload = JsonSerializer.Serialize(input.SnapshotId)
        };
    }

    public Task<JobOutcome> RunAsync(AgentWorkflow workflow, Guid? snapshotId, JobContext context, AgentWorkflowStep step,
        CancellationToken ct) =>
        services.GetRequiredService<AgentRunJobHandler>().RunWorkflowAsync(workflow, snapshotId, context, step, ct);
}
