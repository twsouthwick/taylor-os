using TayOs.Models;
using TayOs.Services;

namespace TayOs.Testing.Fakes;

/// <summary>A single owner's queue for unit tests; no persistence, retries, or worker lease behavior.</summary>
public sealed class InMemoryJobQueue(TimeProvider time) : IJobQueue
{
    private readonly Lock _gate = new();
    private readonly List<EnqueuedJob> _jobs = [];

    public sealed record EnqueuedJob(TabWorkRequest Request, WorkItemProgress Progress);

    public IReadOnlyList<EnqueuedJob> Jobs
    {
        get
        {
            lock (_gate)
                return _jobs.ToArray();
        }
    }

    public Task<WorkItemProgress> EnqueueAsync(TabWorkRequest request, bool replaySafe, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var progress = new WorkItemProgress(Guid.NewGuid().ToString(), request.Source, request.Title,
                WorkItemStatus.Queued, 0, "Queued.", time.GetUtcNow(), [], [], request.Kind, request.ConnectionAlias,
                ReplaySafe: replaySafe);
            _jobs.Add(new(request, progress));
            return Task.FromResult(progress);
        }
    }

    public EnqueuedJob? Claim()
    {
        lock (_gate)
        {
            var index = _jobs.FindIndex(job => job.Progress.Status == WorkItemStatus.Queued);
            return index < 0 ? null : Transition(index, WorkItemStatus.Running, "Running.");
        }
    }

    public bool Finish(string id, WorkItemStatus status, string message)
    {
        if (status is not (WorkItemStatus.Completed or WorkItemStatus.Failed or WorkItemStatus.Reconnect))
            throw new ArgumentOutOfRangeException(nameof(status), status, "A finished job needs a terminal outcome.");

        lock (_gate)
        {
            var index = _jobs.FindIndex(job => job.Progress.Id == id && job.Progress.Status == WorkItemStatus.Running);
            if (index < 0)
                return false;
            Transition(index, status, message);
            return true;
        }
    }

    public bool Cancel(string id)
    {
        lock (_gate)
        {
            var index = _jobs.FindIndex(job => job.Progress.Id == id && job.Progress.CanCancel);
            if (index < 0)
                return false;
            Transition(index, WorkItemStatus.Cancelled, "Cancelled.");
            return true;
        }
    }

    private EnqueuedJob Transition(int index, WorkItemStatus status, string message)
    {
        var job = _jobs[index];
        return _jobs[index] = job with
        {
            Progress = job.Progress with
            {
                Status = status,
                PercentComplete = status == WorkItemStatus.Completed ? 100 : job.Progress.PercentComplete,
                Message = message,
                UpdatedAt = time.GetUtcNow()
            }
        };
    }
}
