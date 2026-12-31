using System.Buffers;
using System.Text;
using System.Text.Json;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Jobs;

/// <summary>One user's dashboard work items over the user's job queue, created for the user by <see cref="UserJobsLink"/>.</summary>
internal sealed class AgentOrchestrator(
    ITayOsUser user,
    IJobQueue queue,
    ProtectedJobData jobData,
    IEnumerable<JobRegistration> handlers,
    IEnumerable<AgentWorkflow>? workflows = null,
    IEnumerable<IWorkItemViewSource>? views = null,
    Services.IJobQueue? enqueue = null) : IAgentOrchestratorService, Services.IJobQueue
{
    private readonly IWorkItemViewSource[] _views = [.. views ?? []];
    private static readonly Encoding PayloadEncoding = new UTF8Encoding(false, true);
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

        return await ((Services.IJobQueue)this).EnqueueAsync(request, handler.ReplaySafe, cancellationToken);
    }

    async Task<WorkItemProgress> Services.IJobQueue.EnqueueAsync(TabWorkRequest request, bool replaySafe, CancellationToken ct) =>
        enqueue is null
            ? ToProgress(await queue.EnqueueAsync(request, replaySafe, ct))
            : await enqueue.EnqueueAsync(request, replaySafe, ct);

    public Task<IReadOnlyList<WorkItemProgress>> GetAllAsync(CancellationToken cancellationToken = default) =>
        queue.ListAsync(ToProgress, cancellationToken);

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
        if (job.OwnerId != user.Id)
        {
            throw new UnauthorizedAccessException("The job does not belong to this user.");
        }

        if (jobData.TryGetProgress(job, out var cached))
        {
            return cached;
        }

        var registration = _handlers.GetValueOrDefault(job.Kind);
        var (source, title) = registration?.Labels is { } labels ? (labels.Source, labels.Title)
            : _workflows.TryGetValue(job.Kind, out var workflow) ? (workflow.Source, workflow.ActionTitle)
            : ReadLabels(job);
        // One unreadable saved result must not hide the owner's other jobs. Worker checkpoint reads stay strict.
        var readable = jobData.TryReadResult(job, out var result);
        var message = readable ? job.Message : $"{job.Message} {UnreadableResultMessage}";
        var progress = new WorkItemProgress(job.Id.ToString(), source, title, job.Status, job.Progress, message,
            job.UpdatedAt, result?.Summaries ?? [], result?.Recommendations ?? [], job.Kind, job.ConnectionAlias,
            job.CancelRequested, job.ReplaySafe, result?.SuccessfulSteps ?? 0, result?.FailedSteps ?? 0)
        {
            ResultCardJson = result?.CardJson,
            ResultCardImages = result?.CardImages,
            ErrorCode = job.Error,
            RepeatScope = registration?.Coalescing switch
            {
                JobCoalescing.SameKind or JobCoalescing.SameKindOrFinishedSinceDue => job.Kind.Name,
                JobCoalescing.SameKindAndConnection => $"{job.Kind.Name}/{job.ConnectionAlias}",
                _ => null,
            },
        };
        if (registration?.Progress is { } project)
        {
            progress = project(progress, job.Payload, result);
        }
        if (_views.Select(source => source.Find(progress)).FirstOrDefault(view => view is not null) is { } view)
        {
            progress = progress with { View = view };
        }

        // A temporarily unavailable protection key shouldn't cache an unreadable result.
        if (readable)
        {
            jobData.CacheProgress(job, progress);
        }
        return progress;
    }

    private static (string Source, string Title) ReadLabels(JobSnapshot job)
    {
        var capacity = PayloadEncoding.GetMaxByteCount(job.Payload.Length);
        if (capacity > 64 * 1024)
        {
            return ReadLabels(PayloadEncoding.GetBytes(job.Payload), job);
        }

        byte[]? rented = null;
        Span<byte> buffer = capacity <= 512 ? stackalloc byte[capacity] : (rented = ArrayPool<byte>.Shared.Rent(capacity));
        try
        {
            return ReadLabels(buffer[..PayloadEncoding.GetBytes(job.Payload, buffer)], job);
        }
        finally
        {
            if (rented is not null)
                ArrayPool<byte>.Shared.Return(rented, clearArray: true);
        }
    }

    // Read only the top-level labels; duplicate properties use the last value, as JsonDocument did.
    private static (string Source, string Title) ReadLabels(ReadOnlySpan<byte> payload, JobSnapshot job)
    {
        var reader = new Utf8JsonReader(payload);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException($"Job {job.Id} has no payload object.");

        Utf8JsonReader source = default, title = default;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var isSource = reader.ValueTextEquals("Source"u8);
            var isTitle = reader.ValueTextEquals("Title"u8);
            reader.Read();
            if (isSource)
                source = reader;
            else if (isTitle)
                title = reader;
            reader.Skip();
        }
        reader.Read(); // Validate trailing content too.

        return (ReadText(source, job.Kind.Name), ReadText(title, job.Kind.Name));

        static string ReadText(Utf8JsonReader value, string fallback) =>
            value.TokenType == JsonTokenType.String && value.GetString() is { Length: > 0 } text ? text : fallback;
    }

    internal const string UnreadableResultMessage = "Its saved result can't be read.";
}
