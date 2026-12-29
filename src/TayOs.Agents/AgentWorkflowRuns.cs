using System.Text.Json;
using Microsoft.Extensions.Options;
using TayOs.Data;
using TayOs.Models;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Agents;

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
    internal JobKind[] RunKinds { get; } = [AgentJobKinds.Run, .. workflows.Select(workflow => workflow.Kind).Distinct()];
}

/// <summary>Admits and runs module workflows with agent runs' approval, hosted-inference and deadline checks.</summary>
internal sealed class AgentWorkflowRuns(AgentRunAdmission admission, IOptionsMonitor<AgentRunOptions> options,
    IServiceProvider services) : IAgentWorkflowRuns
{
    public async Task<JobAdmissionDecision> AdmitAsync(ITayOsUser user, AgentWorkflow workflow, TabWorkRequest request,
        TayOsDbContextBase db, CancellationToken ct)
    {
        if (!options.CurrentValue.AllowHostedInference)
        {
            throw AgentRunJobHandler.InferenceDisabled();
        }
        var input = AgentRunAdmission.Read(request);
        var decision = await admission.AdmitAsync(user, request, input, workflow.Kind, db, ct);
        return decision with
        {
            Payload = JsonSerializer.Serialize(input.SnapshotId)
        };
    }

    public Task<JobOutcome> RunAsync(AgentWorkflow workflow, Guid snapshotId, JobContext context, AgentWorkflowStep step,
        CancellationToken ct) =>
        services.GetRequiredService<AgentRunJobHandler>().RunWorkflowAsync(workflow, snapshotId, context, step, ct);
}

/// <summary>Opens every agent run, including module workflow runs, in Agents → Activity instead of Queue.</summary>
internal sealed class AgentRunViews(AgentWorkflows workflows) : IWorkItemViewSource
{
    private const string PaneId = "agents";
    private const string RunsSection = "runs";

    public WorkItemView? Find(WorkItemProgress progress) => workflows.RunKinds.Contains(progress.Kind)
        ? new("View run", "Agents", PaneId, RunsSection, progress.Id)
        : null;
}
