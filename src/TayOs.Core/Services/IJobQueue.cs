using TayOs.Models;

namespace TayOs.Services;

/// <summary>Enqueues work for an opened user without exposing job storage or worker leases.</summary>
public interface IJobQueue
{
    Task<WorkItemProgress> EnqueueAsync(TabWorkRequest request, bool replaySafe, CancellationToken ct);
}
