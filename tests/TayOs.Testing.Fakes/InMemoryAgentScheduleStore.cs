using TayOs.Services;
using TayOs.Services.Agents;

namespace TayOs.Testing.Fakes;

/// <summary>Owner-keyed agent schedules for unit tests. A single lock stands in for the owner lock.</summary>
public sealed class InMemoryAgentScheduleStore : IAgentScheduleStore, IDueAgentSchedules
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, (Guid OwnerId, AgentScheduleRow Row)> _rows = [];

    /// <summary>Every owner's saved schedules.</summary>
    public IReadOnlyList<(Guid OwnerId, AgentScheduleRow Row)> Rows
    {
        get
        {
            lock (_gate)
                return [.. _rows.Values];
        }
    }

    public Task<IReadOnlyList<AgentScheduleRow>> ListAsync(ITayOsUser user, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
            return Task.FromResult<IReadOnlyList<AgentScheduleRow>>([.. _rows.Values.Where(entry => entry.OwnerId == user.Id)
                .Select(entry => entry.Row).OrderBy(row => row.AgentId, StringComparer.Ordinal).ThenBy(row => row.Id)]);
    }

    public Task<AgentScheduleRow?> FindAsync(ITayOsUser user, Guid id, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
            return Task.FromResult(Owned(user, id));
    }

    public Task AddAsync(ITayOsUser user, AgentScheduleRow row, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (!_rows.TryAdd(row.Id, (user.Id, row)))
                throw new InvalidOperationException("A schedule with this ID already exists.");
        }
        return Task.CompletedTask;
    }

    public Task<AgentScheduleRow?> UpdateAsync(ITayOsUser user, Guid id, Func<AgentScheduleRow, AgentScheduleRow?> change,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (Owned(user, id) is not { } row || change(row) is not { } updated)
                return Task.FromResult<AgentScheduleRow?>(null);
            updated = updated with { Id = id };
            _rows[id] = (user.Id, updated);
            return Task.FromResult<AgentScheduleRow?>(updated);
        }
    }

    public Task<bool> DeleteAsync(ITayOsUser user, Guid id, int expectedRevision, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
            return Task.FromResult(Owned(user, id)?.Revision == expectedRevision && _rows.Remove(id));
    }

    public Task<IReadOnlyList<DueAgentSchedule>> ReadDueAsync(DateTimeOffset now, int limit, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
            return Task.FromResult<IReadOnlyList<DueAgentSchedule>>([.. _rows.Values
                .Where(entry => entry.Row is { Enabled: true, NextDueUtc: { } next } && next <= now)
                .OrderBy(entry => entry.Row.NextDueUtc).Take(limit)
                .Select(entry => new DueAgentSchedule(entry.OwnerId, entry.Row.Id))]);
    }

    private AgentScheduleRow? Owned(ITayOsUser user, Guid id) =>
        _rows.TryGetValue(id, out var entry) && entry.OwnerId == user.Id ? entry.Row : null;
}
