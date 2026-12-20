using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using TayOs.Data;
using TayOs.Models;

namespace TayOs.Services.AgentRuns;

internal sealed class AgentRunOptions
{
    public bool AllowHostedInference { get; set; }
}

/// <summary>A trusted scoped binding, not a tool or a target supplied by the model.</summary>
internal interface IAgentRunTool
{
    string Id { get; }

    // Resolve only the exact target in the current user's scope; return null if it isn't authorized.
    // The revision changes when the target's grant or consent changes.
    Task<AgentRunToolBinding?> BindAsync(AgentRunTarget target, CancellationToken ct);
}

internal sealed record AgentRunToolBinding(AIFunction Function, Guid AuthorizationRevision);

internal sealed class AgentRunToolBindings(IEnumerable<IAgentRunTool> registered)
{
    public async Task<AgentRunToolBinding[]> BindAsync(AgentRunToolSelection[] selections, CancellationToken ct)
    {
        var bindings = new List<AgentRunToolBinding>(selections.Length);
        foreach (var selection in selections)
        {
            ct.ThrowIfCancellationRequested();
            var matches = registered.Where(tool => tool.Id == selection.Id).Take(2).ToArray();
            if (matches.Length != 1)
            {
                throw new JobFailedException("agent_tool_not_configured",
                    "A tool selected for this agent is missing or registered more than once. Check the definition and tool configuration.");
            }

            var binding = await matches[0].BindAsync(selection.Target, ct).WaitAsync(ct);
            if (binding is null || binding.AuthorizationRevision == Guid.Empty)
            {
                throw AccessChanged();
            }
            if (bindings.Any(existing => existing.Function.Name == binding.Function.Name))
            {
                throw new JobFailedException("agent_tool_not_configured", "Two selected tools have the same function name.");
            }
            bindings.Add(binding);
        }
        return [.. bindings];
    }

    public static JobFailedException AccessChanged() => new("agent_target_access",
        "The agent no longer has access to a selected source. Check the source and its permissions, then start a new run.");
}

internal sealed class AgentRunJobHandler(IAgentRunStore store, AgentRunToolBindings tools, ICurrentUser currentUser,
    IAgentFactory agents, IOptions<CopilotOptions> copilot, IOptionsMonitor<AgentRunOptions> options, TimeProvider time)
    : IJobHandler<AgentRunPayload>
{
    internal const int MaxOutputLength = 8_000;

    public async Task<JobOutcome> RunAsync(AgentRunPayload payload, JobExecution execution, CancellationToken ct)
    {
        using var deadline = new CancellationTokenSource(copilot.Value.RunTimeout, time);
        using var run = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        try
        {
            return await ExecuteAsync(payload, execution, run.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw CopilotJobFailures.Map(new CopilotServiceException(CopilotFailure.Timeout));
        }
        catch (Exception exception) when (TransientDatabaseFailure.IsTransient(exception))
        {
            throw AccessUnavailable();
        }
    }

    private async Task<JobOutcome> ExecuteAsync(AgentRunPayload payload, JobExecution execution, CancellationToken ct)
    {
        if (currentUser.User.Id != execution.User.Id)
        {
            throw new UnauthorizedAccessException("The agent run requires its owner's scope.");
        }
        if (await store.FindAsync(execution.Id, ct) is not { } saved || saved.Input.SnapshotId != payload.SnapshotId)
        {
            throw AgentRunStore.UnreadableConfiguration();
        }

        var definition = saved.Input.Definition;
        RequireInference(saved.Input);
        var bound = await tools.BindAsync(definition.Tools, ct);
        var request = new AgentRequest("tayos-run-agent", definition.Instructions)
        {
            Tools = bound.Select(binding => binding.Function).ToArray()
        };

        var (_, reply) = await CopilotJobFailures.RunAsync(() => CopilotRuns.RunAsync(agents, copilot.Value, time,
            execution.User.Id, request, _ => Task.FromResult(true),
            _ => $"Run the configured task and return a plain-text result of at most {MaxOutputLength} characters.",
            ct, beforeDispatch: RecheckAsync), ct);
        if (reply?.Text is not { Length: <= MaxOutputLength } text || string.IsNullOrWhiteSpace(text))
        {
            throw CopilotReplies.InvalidOutput();
        }
        var output = CopilotReplies.Clean(text, MaxOutputLength);
        if (output.Length == 0)
        {
            throw CopilotReplies.InvalidOutput();
        }

        // Only the worker's lease-fenced finish publishes a result; no attempt checkpoints model output.
        await RecheckAsync(ct);
        return new JobOutcome(new JobResult(
            [new TabSummary(execution.Id.ToString(), "Agent result", output, Source: "agents")], [], 1, 0),
            "Agent run completed.");

        async Task RecheckAsync(CancellationToken token)
        {
            RequireInference(saved.Input);
            AgentRunToolBinding[] current;
            try
            {
                current = await tools.BindAsync(definition.Tools, token);
            }
            catch (Exception exception) when (TransientDatabaseFailure.IsTransient(exception))
            {
                throw AccessUnavailable();
            }
            if (!current.Select(Identity).SequenceEqual(bound.Select(Identity)))
            {
                throw AgentRunToolBindings.AccessChanged();
            }
            token.ThrowIfCancellationRequested();
            RequireInference(saved.Input);

            static (Guid Revision, string Name) Identity(AgentRunToolBinding binding) =>
                (binding.AuthorizationRevision, binding.Function.Name);
        }
    }

    private void RequireInference(AgentRunInput input)
    {
        if (!input.HostedInferenceApproved)
        {
            throw new JobFailedException("agent_inference_not_authorized", "Hosted inference was not authorized for this run.");
        }
        if (!options.CurrentValue.AllowHostedInference)
        {
            throw new JobFailedException("agent_inference_disabled",
                "Hosted inference for agent runs is disabled. Ask the operator to enable AgentRuns:AllowHostedInference.");
        }
    }

    private static TransientJobException AccessUnavailable() =>
        new("Taylor OS couldn't read the agent configuration or current access.", "agent_run_database");
}
