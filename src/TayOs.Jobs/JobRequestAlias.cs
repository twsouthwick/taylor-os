namespace TayOs.Jobs;

/// <summary>
/// Another idempotency key acknowledged with an existing job, such as a refresh request that coalesced
/// into one already queued. Replaying the key returns that job instead of queueing new work.
/// </summary>
internal sealed class JobRequestAlias : IOwnedEntity
{
    public Guid OwnerId { get; set; }
    public required string IdempotencyKey { get; set; }
    public Guid JobId { get; set; }
}
