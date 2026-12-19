using TayOs.Models;

namespace TayOs.Services;

public interface IAgentOrchestratorService
{
    Task<WorkItemProgress> QueueAsync(TabWorkRequest request, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<WorkItemProgress>> GetAllAsync(CancellationToken cancellationToken = default);
    Task<WorkItemProgress?> GetByIdAsync(string workItemId, CancellationToken cancellationToken = default);
    Task<bool> CancelAsync(string workItemId, CancellationToken cancellationToken = default);
    Task<WorkItemProgress?> RetryAsync(string workItemId, CancellationToken cancellationToken = default);
}
