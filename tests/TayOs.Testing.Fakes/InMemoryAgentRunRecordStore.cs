using TayOs.Models;
using TayOs.Services;
using TayOs.Services.Agents;

namespace TayOs.Testing.Fakes;

/// <summary>
/// Keeps each owner's agent jobs in memory. Tests save records with <see cref="Save"/>; reads return only the opened
/// owner's records, like the job store.
/// </summary>
public sealed class InMemoryAgentRunRecordStore : IAgentRunRecordStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<(Guid OwnerId, Guid Id), (AgentRunRecord Record, string? ResultJson)> _jobs = [];

    /// <summary>Adds or replaces an owner's job and its result JSON, which is null when it has none or it can't be read.</summary>
    public void Save(Guid ownerId, AgentRunRecord record, string? resultJson = null)
    {
        lock (_gate)
            _jobs[(ownerId, record.Id)] = (record, resultJson);
    }

    /// <summary>The owner's saved job, or null.</summary>
    public AgentRunRecord? Get(Guid ownerId, Guid id)
    {
        lock (_gate)
            return _jobs.TryGetValue((ownerId, id), out var job) ? job.Record : null;
    }

    public Task<IReadOnlyList<AgentRunRecord>> ListAsync(ITayOsUser user, IReadOnlyCollection<JobKind> kinds,
        long? beforeSequence, int limit, CancellationToken ct) => Read<IReadOnlyList<AgentRunRecord>>(ct, () => [.. Owned(user)
            .Where(job => kinds.Contains(job.Kind) && (beforeSequence is not { } cursor || job.Sequence < cursor))
            .OrderByDescending(job => job.Sequence).Take(limit)]);

    public Task<AgentRunRecord?> FindAsync(ITayOsUser user, Guid id, IReadOnlyCollection<JobKind> kinds, CancellationToken ct) =>
        Read(ct, () => Owned(user).SingleOrDefault(job => job.Id == id && kinds.Contains(job.Kind)));

    public Task<IReadOnlyList<Guid>> ListCompletedAsync(ITayOsUser user, JobKind kind, CancellationToken ct) =>
        Read<IReadOnlyList<Guid>>(ct, () => [.. Owned(user).Where(job => job.Kind == kind && job.Status == WorkItemStatus.Completed)
            .OrderByDescending(job => job.CompletedAt).ThenByDescending(job => job.Sequence).Select(job => job.Id)]);

    public Task<IReadOnlyList<AgentRunRecord>> ReadAsync(ITayOsUser user, IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        Read<IReadOnlyList<AgentRunRecord>>(ct, () => [.. Owned(user).Where(job => ids.Contains(job.Id))]);

    public Task<string?> ReadResultAsync(ITayOsUser user, Guid id, CancellationToken ct) =>
        Read(ct, () => _jobs.TryGetValue((user.Id, id), out var job) ? job.ResultJson : null);

    private IEnumerable<AgentRunRecord> Owned(ITayOsUser user) =>
        _jobs.Where(entry => entry.Key.OwnerId == user.Id).Select(entry => entry.Value.Record);

    private Task<T> Read<T>(CancellationToken ct, Func<T> read)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
            return Task.FromResult(read());
    }
}
