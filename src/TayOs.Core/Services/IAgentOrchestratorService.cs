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
