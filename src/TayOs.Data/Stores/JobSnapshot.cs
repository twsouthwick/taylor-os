using TayOs.Models;

namespace TayOs.Data;

internal sealed record JobSnapshot
{
    public Guid Id { get; init; }
    public Guid ExecutionId { get; init; }
    public Guid OwnerId { get; init; }
    public string? ConnectionAlias { get; init; }
    public JobKind Kind { get; init; }
    public string Payload { get; init; } = null!;
    public WorkItemStatus Status { get; init; }
    public int Attempts { get; init; }
    public bool ReplaySafe { get; init; }
    public int Progress { get; init; }
    public int Checkpoint { get; init; }
    public string Message { get; init; } = "Queued.";
    public string? Result { get; init; }
    public string? Error { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
    public Guid? LeaseToken { get; init; }
    public bool CancelRequested { get; init; }

    internal TayOsUser CreateUserForExecution() => TayOsUser.FromClaimedJob(OwnerId);
}
