using TayOs.Services;
using TayOs.Models;

namespace TayOs.Data;

internal sealed class Job : IOwnedEntity
{
    public Guid Id { get; set; }
    public Guid ExecutionId { get; set; }
    public long Sequence { get; set; }
    public Guid OwnerId { get; set; }
    public string? ConnectionAlias { get; set; }
    public JobKind Kind { get; set; }
    public string Lane { get; set; } = null!;
    public string IdempotencyKey { get; set; } = null!;
    public string Payload { get; set; } = null!;
    public string? ProtectedInput { get; init; }
    public WorkItemStatus Status { get; set; }
    public int Attempts { get; set; }
    public bool ReplaySafe { get; set; }
    public int Progress { get; set; }
    public int Checkpoint { get; set; }
    public string Message { get; set; } = "Queued.";
    public string? Result { get; set; }
    public string? Error { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset AvailableAt { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public DateTimeOffset? LeaseUntil { get; set; }
    public Guid? LeaseToken { get; set; }
    public bool CancelRequested { get; set; }

    internal JobState ToState() => new()
    {
        Id = Id, OwnerId = OwnerId, ExecutionId = ExecutionId, Sequence = Sequence, Kind = Kind, ConnectionAlias = ConnectionAlias,
        Status = Status, Payload = Payload, Message = Message, Result = Result, CreatedAt = CreatedAt, UpdatedAt = UpdatedAt,
        CompletedAt = CompletedAt
    };

    internal JobSnapshot ToSnapshot() => new()
    {
        Id = Id, ExecutionId = ExecutionId, OwnerId = OwnerId, ConnectionAlias = ConnectionAlias,
        Kind = Kind, Payload = Payload, Status = Status, Attempts = Attempts, ReplaySafe = ReplaySafe,
        Progress = Progress, Checkpoint = Checkpoint, Message = Message, Result = Result, Error = Error,
        UpdatedAt = UpdatedAt, LeaseToken = LeaseToken, CancelRequested = CancelRequested
    };
}
