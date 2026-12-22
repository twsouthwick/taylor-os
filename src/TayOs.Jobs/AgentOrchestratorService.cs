using System.Text.Json;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services.News;

namespace TayOs.Jobs;

internal sealed class PostgresAgentOrchestrator(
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
        Guid? calendarPreviewId = null;
        var (source, title) = job.Kind switch
        {
            var kind when kind == NewsJobKinds.RefreshNews => (NewsRefreshRequest.Source, NewsRefreshRequest.Title),
            var kind when _workflows.TryGetValue(kind, out var workflow) => (workflow.Source, workflow.ActionTitle),
            _ => Labels()
        };
        // One unreadable saved result must not hide the owner's other jobs. Worker checkpoint reads stay strict.
        var message = queue.TryReadResult(job, out var result) ? job.Message : $"{job.Message} {UnreadableResultMessage}";
        return new WorkItemProgress(job.Id.ToString(), source, title, job.Status, job.Progress, message,
            job.UpdatedAt, result?.Summaries ?? [], result?.Recommendations ?? [], job.Kind, job.ConnectionAlias,
            job.CancelRequested, job.ReplaySafe, result?.SuccessfulSteps ?? 0, result?.FailedSteps ?? 0)
        {
            ResultCardJson = result?.CardJson,
            CalendarPreviewExpires = result?.GetSection<CalendarPreviewInfo>(CalendarJobs.PreviewExpiresSection)?.Expires,
            ConfirmedCalendarPreviewId = calendarPreviewId
        };

        // A module's payload is its own type; show its Source and Title when it has them, and otherwise the kind.
        (string Source, string Title) Labels()
        {
            using var payload = JsonDocument.Parse(job.Payload);
            if (payload.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new JsonException($"Job {job.Id} has no payload object.");
            }
            var root = payload.RootElement;
            if (root.TryGetProperty(nameof(DashboardJobPayload.CalendarPreviewId), out var preview) && preview.ValueKind == JsonValueKind.String)
            {
                calendarPreviewId = preview.GetGuid();
            }
            return (Text(nameof(DashboardJobPayload.Source)), Text(nameof(DashboardJobPayload.Title)));

            string Text(string name) =>
                root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text
                    ? text : job.Kind.Name;
        }
    }

    internal const string UnreadableResultMessage = "Its saved result can't be read.";
}
