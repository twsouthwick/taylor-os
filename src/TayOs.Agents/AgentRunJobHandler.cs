using Microsoft.Extensions.Options;
using TayOs.Data;
using TayOs.Plugins;

namespace TayOs.Agents;

internal sealed class AgentRunOptions
{
    public bool AllowHostedInference { get; set; }

    /// <summary>
    /// Upper bound for a single-node run or one nested turn, following <c>Copilot:RunTimeout</c>.
    /// </summary>
    public TimeSpan RunTimeout { get; set; } = TimeSpan.FromMinutes(2);
    public TimeSpan TreeRunTimeout { get; set; } = TimeSpan.FromMinutes(10);
}

internal sealed class AgentRunJobHandler(IOptionsMonitor<AgentRunOptions> options, TimeProvider time,
    BuiltInAgentCatalog definitions, AgentWorkflows workflows, ITransientFailureDetector failures)
    : IJobHandler<AgentRunPayload>
{
    internal const int MaxOutputLength = 8_000;
    internal const string SourcesSection = "AgentRunSources";
    internal const string SourceStatusesSection = "AgentRunSourceStatuses";

    public Task<JobOutcome> RunAsync(AgentRunPayload payload, JobContext context, CancellationToken ct) =>
        RunWithDeadlineAsync(payload.SnapshotId, context, null, ct);

    internal Task<JobOutcome> RunWorkflowAsync(AgentWorkflow workflow, Guid snapshotId, JobContext context,
        AgentWorkflowStep step, CancellationToken ct) => RunWithDeadlineAsync(snapshotId, context, (workflow, step), ct);

    private async Task<JobOutcome> RunWithDeadlineAsync(Guid snapshotId, JobContext context,
        (AgentWorkflow Workflow, AgentWorkflowStep Step)? workflow, CancellationToken ct)
    {
        var limits = options.CurrentValue;
        var started = time.GetTimestamp();
        using var deadline = new CancellationTokenSource(limits.RunTimeout, time);
        using var run = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        var isTree = false;
        try
        {
            if (context.Job.ConnectionAlias is not null)
            {
                throw AgentRunToolBindings.AccessChanged();
            }
            var agents = UserAgents.Of(context.User);
            if (await agents.RunStore.FindAsync(context.Job.Id, run.Token).WaitAsync(run.Token) is not { } saved
                || saved.Input.SnapshotId != snapshotId)
            {
                throw AgentRunStore.UnreadableConfiguration();
            }

            RequireInference(saved.Input);
            if (saved.Job.ConnectionAlias is not null)
            {
                throw AgentRunToolBindings.AccessChanged();
            }
            isTree = saved.Input.Definition.Subagents.Length > 0;
            if (!isTree)
            {
                return await ExecuteAsync(saved.Input, agents.Tools, context, workflow, limits, run.Token);
            }

            var remaining = limits.TreeRunTimeout - time.GetElapsedTime(started);
            ct.ThrowIfCancellationRequested();
            if (remaining <= TimeSpan.Zero)
            {
                throw TreeTimeout();
            }
            using var treeDeadline = new CancellationTokenSource(remaining, time);
            using var tree = CancellationTokenSource.CreateLinkedTokenSource(ct, treeDeadline.Token);
            try
            {
                return await ExecuteAsync(saved.Input, agents.Tools, context, workflow, limits, tree.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && treeDeadline.IsCancellationRequested)
            {
                throw TreeTimeout();
            }
        }
        catch (OperationCanceledException) when (!isTree && !ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TransientJobException("Copilot didn't respond in time.", "copilot_timeout");
        }
        catch (Exception exception) when (failures.IsTransient(exception))
        {
            throw AccessUnavailable();
        }
    }

    private async Task<JobOutcome> ExecuteAsync(AgentRunInput input, AgentRunToolBindings tools, JobContext context,
        (AgentWorkflow Workflow, AgentWorkflowStep Step)? workflow, AgentRunOptions limits, CancellationToken ct)
    {
        var definition = input.Definition;
        var builtIn = definitions.Validate(definition);
        var catalog = new Dictionary<string, BuiltInAgentDefinition>(StringComparer.Ordinal);
        if (builtIn is not null)
        {
            catalog.Add(AgentSubagents.RootPath, builtIn);
        }
        foreach (var (path, node) in definition.Nodes().Skip(1))
        {
            try
            {
                if (definitions.Validate(node) is { } pinned)
                {
                    catalog.Add(path, pinned);
                }
            }
            catch (JobFailedException exception)
            {
                throw AgentRunTurns.NodeFailure(path, exception);
            }
        }
        var found = workflows.Find(definition);
        if (workflow is { } expected
            ? found != expected.Workflow || input.Trigger != AgentRunTrigger.EntryPoint
            : found is not null)
        {
            throw (workflow?.Workflow ?? found)!.EntryPointRequired();
        }
        var approval = input.Authorization ?? throw AgentRunToolBindings.NotAuthorized();
        var bound = await tools.BindApprovedAsync(definition, approval, ct);
        if (workflow is not null)
        {
            return await workflow.Value.Step(definition.Instructions, context, RecheckAsync, ct);
        }
        var timeZone = input.Schedule?.TimeZoneId is { } id && TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone)
            ? zone : null;
        var turns = new AgentRunTurns(context, tools, bound, catalog, limits, time, timeZone,
            () => RequireInference(input), RecheckAsync, ct);
        return await turns.RunAsync(definition);

        async Task RecheckAsync(CancellationToken token)
        {
            RequireInference(input);
            foreach (var node in bound)
            {
                try
                {
                    await tools.RecheckAsync(node, token);
                }
                catch (JobFailedException exception) when (node.Path != AgentSubagents.RootPath)
                {
                    throw AgentRunTurns.NodeFailure(node.Path, exception);
                }
                catch (Exception exception) when (failures.IsTransient(exception))
                {
                    throw node.Path == AgentSubagents.RootPath ? AccessUnavailable()
                        : AgentRunTurns.NodeFailure(node.Path, AccessUnavailable());
                }
            }
            token.ThrowIfCancellationRequested();
            RequireInference(input);
        }
    }

    private void RequireInference(AgentRunInput input)
    {
        if (!input.HostedInferenceApproved)
        {
            throw new JobFailedException("agent_inference_not_authorized", "Hosted inference was not authorized for this run.");
        }
        RequireInferenceEnabled();
    }

    private void RequireInferenceEnabled()
    {
        if (!options.CurrentValue.AllowHostedInference)
        {
            throw InferenceDisabled();
        }
    }

    internal static JobFailedException InferenceDisabled() => new("agent_inference_disabled",
        "Hosted inference for agent runs is disabled. Ask the operator to enable AgentRuns:AllowHostedInference.");

    internal static TransientJobException AccessUnavailable() =>
        new("Taylor OS couldn't read the agent configuration or current access.", "agent_run_database");

    private static JobFailedException TreeTimeout() =>
        new("agent_tree_timeout", "The agent tree did not finish before its run deadline. Nothing was saved.");
}
