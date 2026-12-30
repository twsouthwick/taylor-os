using TayOs.Models;

namespace TayOs.Services.Agents;

/// <summary>
/// One of the opened owner's agent jobs, such as a run or a definition review. <see cref="InputJson"/> is the job's
/// decrypted input, or null when it can't be read; it's only ever read for the job's own owner.
/// </summary>
public sealed record AgentRunRecord(Guid Id, JobKind Kind, long Sequence, WorkItemStatus Status, int Attempts,
    string Message, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    public string? ConnectionAlias { get; init; }
    public string? Error { get; init; }
    public bool CancelRequested { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
    public string? InputJson { get; init; }
}

/// <summary>Reads the agent jobs of the user each call names. No call returns another owner's jobs.</summary>
public interface IAgentRunRecordStore
{
    /// <summary>The newest jobs of the given kinds, before <paramref name="beforeSequence"/> when it's set.</summary>
    Task<IReadOnlyList<AgentRunRecord>> ListAsync(ITayOsUser user, IReadOnlyCollection<JobKind> kinds, long? beforeSequence,
        int limit, CancellationToken ct);

    /// <summary>The job, when it's one of the user's and of one of the given kinds.</summary>
    Task<AgentRunRecord?> FindAsync(ITayOsUser user, Guid id, IReadOnlyCollection<JobKind> kinds, CancellationToken ct);

    /// <summary>The user's completed jobs of a kind, the most recently completed first.</summary>
    Task<IReadOnlyList<Guid>> ListCompletedAsync(ITayOsUser user, JobKind kind, CancellationToken ct);

    /// <summary>The user's jobs among <paramref name="ids"/>, in any order.</summary>
    Task<IReadOnlyList<AgentRunRecord>> ReadAsync(ITayOsUser user, IReadOnlyCollection<Guid> ids, CancellationToken ct);

    /// <summary>
    /// The decrypted result JSON of one of the user's jobs, or null when it has none or it can't be read.
    /// </summary>
    Task<string?> ReadResultAsync(ITayOsUser user, Guid id, CancellationToken ct);
}
