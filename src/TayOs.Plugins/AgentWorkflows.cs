using Microsoft.Extensions.DependencyInjection;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Plugins;

/// <summary>
/// A built-in agent whose run its module carries out with its own inputs and validation, instead of a general tool-using
/// run. It starts only from the module's own entry point, as a job of <see cref="Kind"/> that the module registers.
/// Agent runs admit and run it through <see cref="IAgentWorkflowRuns"/>, so it keeps their approval, inference and
/// deadline checks.
/// </summary>
public sealed record AgentWorkflow(BuiltInAgentDefinition Definition, JobKind Kind, string Source, string ActionTitle,
    string EntryPointErrorCode, string EntryPointMessage)
{
    /// <summary>Whether a saved built-in definition is this workflow's agent.</summary>
    public bool Matches(string id, string revision) => id == Definition.Id && revision == Definition.Version;

    /// <summary>The failure for a run that didn't start from the module's entry point.</summary>
    public JobFailedException EntryPointRequired() => new(EntryPointErrorCode, EntryPointMessage);

    /// <summary>
    /// Maps a completed run's saved job result to what agent run history shows. Without one, history reads the standard
    /// agent run summary and sections.
    /// </summary>
    public AgentWorkflowResultProjector? ResultProjector { get; init; }
}

/// <summary>The text, source links and source statuses agent run history shows for a workflow run.</summary>
public sealed record AgentWorkflowResult(string Text, IReadOnlyList<SourceAttribution> Sources)
{
    public IReadOnlyList<string> SourceStatuses { get; init; } = [];
}

/// <summary>
/// Projects a workflow job's saved <paramref name="result"/> and final <paramref name="message"/> to its run result, or
/// returns <see langword="null"/> when the result can't be read.
/// </summary>
public delegate AgentWorkflowResult? AgentWorkflowResultProjector(JobResult result, string message);

/// <summary>Runs the workflow's own step. <paramref name="authorize"/> rechecks the run's approval and must run before any send.</summary>
public delegate Task<JobOutcome> AgentWorkflowStep(string instructions, JobContext context, Func<CancellationToken, Task> authorize,
    CancellationToken ct);

/// <summary>Agent runs (`TayOs.Agents`), which admit and run module agent workflows.</summary>
public interface IAgentWorkflowRuns
{
    /// <summary>Admits an entry-point request for <paramref name="workflow"/>. The decision's payload is what the job receives.</summary>
    Task<JobAdmissionDecision> AdmitAsync(ITayOsUser user, AgentWorkflow workflow, TabWorkRequest request,
        TayOsDbContextBase db, CancellationToken ct);

    /// <summary>Runs an admitted job using its saved approval snapshot.</summary>
    Task<JobOutcome> RunAsync(AgentWorkflow workflow, Guid snapshotId, JobContext context, AgentWorkflowStep step,
        CancellationToken ct);
}

public static class AgentWorkflowExtensions
{
    extension(ITayOsBuilder builder)
    {
        /// <summary>Registers the workflow's built-in agent and lets agent runs recognize it.</summary>
        public ITayOsBuilder AddAgentWorkflow(AgentWorkflow workflow)
        {
            ArgumentNullException.ThrowIfNull(workflow);
            builder.AddBuiltInAgent(workflow.Definition);
            builder.Builder.Services.AddSingleton(workflow);
            return builder;
        }
    }
}
