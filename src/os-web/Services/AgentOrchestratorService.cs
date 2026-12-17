using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TayOs.Data;
using TayOs.Models;

namespace TayOs.Services;

public interface IAgentOrchestratorService
{
    Task<WorkItemProgress> QueueAsync(Guid ownerId, TabWorkRequest request, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<WorkItemProgress>> GetAllAsync(Guid ownerId, CancellationToken cancellationToken = default);
    Task<WorkItemProgress?> GetByIdAsync(Guid ownerId, string workItemId, CancellationToken cancellationToken = default);
    Task<bool> CancelAsync(Guid ownerId, string workItemId, CancellationToken cancellationToken = default);
    Task<WorkItemProgress?> RetryAsync(Guid ownerId, string workItemId, CancellationToken cancellationToken = default);
}

internal sealed class PostgresAgentOrchestrator(
    PostgresJobQueue queue,
    OwnerScopedDbContextFactory contexts,
    IEnumerable<JobHandlerRegistration> handlers) : IAgentOrchestratorService
{
    private readonly IReadOnlyDictionary<JobKind, JobHandlerRegistration> _handlers = handlers.ToDictionary(handler => handler.Kind);

    public async Task<WorkItemProgress> QueueAsync(Guid ownerId, TabWorkRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Source);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Title);
        if (request.Id.Length > 120 || !_handlers.TryGetValue(request.Kind, out var handler))
        {
            throw new ArgumentException("Queue a registered job kind with a request ID of at most 120 characters.", nameof(request));
        }

        return ToProgress(await queue.EnqueueAsync(ownerId, request, handler.ReplaySafe, cancellationToken));
    }

    public async Task<IReadOnlyList<WorkItemProgress>> GetAllAsync(Guid ownerId, CancellationToken cancellationToken = default)
    {
        await using var db = await contexts.CreateDbContextAsync(ownerId, cancellationToken);
        var jobs = db.Jobs.AsNoTracking();
        var active = await jobs.Where(j => j.Status == WorkItemStatus.Queued || j.Status == WorkItemStatus.Running)
            .OrderBy(j => j.Sequence).ToListAsync(cancellationToken);
        var recent = await jobs.Where(j => j.Status != WorkItemStatus.Queued && j.Status != WorkItemStatus.Running)
            .OrderByDescending(j => j.UpdatedAt).Take(50).ToListAsync(cancellationToken);
        return active.Where(j => recent.All(terminal => terminal.Id != j.Id)).Concat(recent).Select(ToProgress).ToList();
    }

    public async Task<WorkItemProgress?> GetByIdAsync(Guid ownerId, string workItemId, CancellationToken cancellationToken = default)
    {
        var id = Guid.Parse(workItemId);
        await using var db = await contexts.CreateDbContextAsync(ownerId, cancellationToken);
        var job = await db.Jobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == id, cancellationToken);
        return job is null ? null : ToProgress(job);
    }

    public Task<bool> CancelAsync(Guid ownerId, string workItemId, CancellationToken cancellationToken = default) =>
        queue.CancelAsync(ownerId, Guid.Parse(workItemId), cancellationToken);

    public async Task<WorkItemProgress?> RetryAsync(Guid ownerId, string workItemId, CancellationToken cancellationToken = default)
    {
        var job = await queue.RetryAsync(ownerId, Guid.Parse(workItemId), cancellationToken);
        return job is null ? null : ToProgress(job);
    }

    private WorkItemProgress ToProgress(Job job)
    {
        var (source, title) = job.Kind == JobKind.RefreshNews
            ? (News.NewsRefreshJobHandler.Source, News.NewsRefreshJobHandler.Title)
            : DashboardLabels();
        // One unreadable saved result must not hide the owner's other jobs. Worker checkpoint reads stay strict.
        var message = queue.TryReadResult(job, out var result) ? job.Message : $"{job.Message} {UnreadableResultMessage}";
        return new WorkItemProgress(job.Id.ToString(), source, title, job.Status, job.Progress, message,
            job.UpdatedAt, result?.Summaries ?? [], result?.Recommendations ?? [], job.Kind, job.ConnectionAlias,
            job.CancelRequested, job.ReplaySafe, result?.SuccessfulSteps ?? 0, result?.FailedSteps ?? 0);

        (string Source, string Title) DashboardLabels()
        {
            var payload = JsonSerializer.Deserialize<DashboardJobPayload>(job.Payload)
                ?? throw new JsonException($"Job {job.Id} has no dashboard payload.");
            return (payload.Source, payload.Title);
        }
    }

    internal const string UnreadableResultMessage = "Its saved result can't be read.";
}
