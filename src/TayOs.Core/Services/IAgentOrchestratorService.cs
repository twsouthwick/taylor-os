using TayOs.Models;

namespace TayOs.Services;

/// <summary>One user's dashboard work items. Read it from <c>user.Jobs</c>.</summary>
public interface IAgentOrchestratorService
{
    Task<WorkItemProgress> QueueAsync(TabWorkRequest request, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<WorkItemProgress>> GetAllAsync(CancellationToken cancellationToken = default);
    Task<WorkItemProgress?> GetByIdAsync(string workItemId, CancellationToken cancellationToken = default);
    Task<bool> CancelAsync(string workItemId, CancellationToken cancellationToken = default);
    Task<WorkItemProgress?> RetryAsync(string workItemId, CancellationToken cancellationToken = default);
}

public static class JobUserExtensions
{
    extension(ITayOsUser user)
    {
        /// <summary>The user's dashboard work items: queue, list, cancel and retry the user's own jobs.</summary>
        public IAgentOrchestratorService Jobs => user.Features.Get<IAgentOrchestratorService>()
            ?? throw new InvalidOperationException("The Taylor OS user wasn't opened with jobs.");
    }
}
