using System.Text.Json;
using TayOs.Data;
using TayOs.Models;

namespace TayOs.Jobs;

internal sealed class AgentOrchestrator(
    IJobQueue queue,
    IEnumerable<JobRegistration> handlers,
    IEnumerable<AgentWorkflow>? workflows = null) : IAgentOrchestratorService
{
    private readonly IReadOnlyDictionary<JobKind, JobRegistration> _handlers = handlers.ToDictionary(handler => handler.Kind);

    // An agent workflow's payload is a snapshot reference, so its labels come from the workflow.
    private readonly IReadOnlyDictionary<JobKind, AgentWorkflow> _workflows = (workflows ?? [])
        .DistinctBy(workflow => workflow.Kind).ToDictionary(workflow => workflow.Kind);

    public async Task<WorkItemProgress> QueueAsync(TabWorkRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Source);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Title);
        if (request.Id.Length > 120 || !_handlers.TryGetValue(request.Kind, out var handler))
        {
            throw new ArgumentException("Queue a registered job kind with a request ID of at most 120 characters.", nameof(request));
        }

        return ToProgress(await queue.EnqueueAsync(request, handler.ReplaySafe, cancellationToken));
    }

    public async Task<IReadOnlyList<WorkItemProgress>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        return (await queue.ListAsync(cancellationToken)).Select(ToProgress).ToList();
    }

    public async Task<WorkItemProgress?> GetByIdAsync(string workItemId, CancellationToken cancellationToken = default)
    {
        var id = Guid.Parse(workItemId);
        var job = await queue.GetAsync(id, cancellationToken);
        return job is null ? null : ToProgress(job);
    }

    public Task<bool> CancelAsync(string workItemId, CancellationToken cancellationToken = default) =>
        queue.CancelAsync(Guid.Parse(workItemId), cancellationToken);

    public async Task<WorkItemProgress?> RetryAsync(string workItemId, CancellationToken cancellationToken = default)
    {
        var job = await queue.RetryAsync(Guid.Parse(workItemId), cancellationToken);
        return job is null ? null : ToProgress(job);
    }

    private WorkItemProgress ToProgress(JobSnapshot job)
    {
        var registration = _handlers.GetValueOrDefault(job.Kind);
        var (source, title) = registration?.Labels is { } labels ? (labels.Source, labels.Title)
            : _workflows.TryGetValue(job.Kind, out var workflow) ? (workflow.Source, workflow.ActionTitle)
            : Labels();
        // One unreadable saved result must not hide the owner's other jobs. Worker checkpoint reads stay strict.
        var message = queue.TryReadResult(job, out var result) ? job.Message : $"{job.Message} {UnreadableResultMessage}";
        var progress = new WorkItemProgress(job.Id.ToString(), source, title, job.Status, job.Progress, message,
            job.UpdatedAt, result?.Summaries ?? [], result?.Recommendations ?? [], job.Kind, job.ConnectionAlias,
            job.CancelRequested, job.ReplaySafe, result?.SuccessfulSteps ?? 0, result?.FailedSteps ?? 0)
        {
            ResultCardJson = result?.CardJson
        };
        return registration?.Progress is { } project ? project(progress, job.Payload, result) : progress;

        // A module's payload is its own type; show its Source and Title when it has them, and otherwise the kind.
        (string Source, string Title) Labels()
        {
            using var payload = JsonDocument.Parse(job.Payload);
            if (payload.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new JsonException($"Job {job.Id} has no payload object.");
            }
            var root = payload.RootElement;
            return (Text(nameof(DashboardJobPayload.Source)), Text(nameof(DashboardJobPayload.Title)));

            string Text(string name) =>
                root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text
                    ? text : job.Kind.Name;
        }
    }

    internal const string UnreadableResultMessage = "Its saved result can't be read.";
}
