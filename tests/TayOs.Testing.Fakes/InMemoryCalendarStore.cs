using TayOs.Calendar;

namespace TayOs.Testing.Fakes;

/// <summary>
/// One owner's calendar settings and saved previews. Connections are added by the test; a fence holds its lease until
/// <see cref="LoseLease"/> is called for its job. It models no transactions; keep PostgreSQL tests for those.
/// </summary>
public sealed class InMemoryCalendarStore(Guid ownerId, TimeProvider? clock = null) : ICalendarStore
{
    private readonly Lock _gate = new();
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Dictionary<string, Entry> _connections = new(StringComparer.Ordinal);
    // Generations outlive a disconnect, so a re-added alias never reads the removed connection's cached agenda.
    private readonly Dictionary<string, long> _nextGenerations = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, CalendarSealedPlan> _plans = [];
    private readonly HashSet<Guid> _completed = [];
    private readonly HashSet<Guid> _lostLeases = [];
    private int _holds;

    public Guid OwnerId => ownerId;

    /// <summary>The number of write holds not yet released.</summary>
    public int OpenHolds => Volatile.Read(ref _holds);

    public IReadOnlyList<CalendarSealedPlan> Plans
    {
        get { lock (_gate) return [.. _plans.Values]; }
    }

    /// <summary>Adds a connection with calendar read access, or replaces it with a new revision and cache generation.</summary>
    public CalendarConnection Connect(string alias, string displayName, string provider = "fake")
    {
        lock (_gate)
        {
            _connections.TryGetValue(alias, out var existing);
            var entry = new Entry(new(alias, Guid.NewGuid(), NextGeneration(alias)), displayName, provider);
            if (existing is not null)
                entry = entry with { Excluded = existing.Excluded, Revisions = existing.Revisions, SyncedAt = existing.SyncedAt };
            _connections[alias] = entry;
            return entry.Connection;
        }
    }

    /// <summary>Removes calendar access for the connection, as a disconnect does.</summary>
    public bool Disconnect(string alias)
    {
        lock (_gate)
            return _connections.Remove(alias);
    }

    /// <summary>Marks a preview job completed, as the worker does when its handler returns.</summary>
    public void CompletePreview(Guid previewId)
    {
        lock (_gate)
            _completed.Add(previewId);
    }

    /// <summary>Makes the job's attempt lose its lease, as a cancellation or a newer claim does.</summary>
    public void LoseLease(Guid jobId)
    {
        lock (_gate)
            _lostLeases.Add(jobId);
    }

    public Task<IReadOnlyList<CalendarConnectionSettings>> ReadSettingsAsync(IReadOnlyCollection<string>? providerIds,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            IReadOnlyList<CalendarConnectionSettings> settings = _connections.Values
                .Where(entry => providerIds is null || providerIds.Contains(entry.Provider))
                .OrderBy(entry => entry.DisplayName, StringComparer.Ordinal).ThenBy(entry => entry.Connection.Alias, StringComparer.Ordinal)
                .Select(Settings).ToArray();
            return Task.FromResult(settings);
        }
    }

    public Task<CalendarConnectionSettings?> ReadSettingsAsync(string alias, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
            return Task.FromResult(_connections.TryGetValue(alias, out var entry) ? Settings(entry) : null);
    }

    public Task<CalendarConnection?> ReadConnectionAsync(string alias, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
            return Task.FromResult(Current(alias));
    }

    public Task<bool> SetIncludedAsync(CalendarConnection connection, string calendarId, bool included, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (connection != Current(connection.Alias))
                return Task.FromResult(false);
            var entry = _connections[connection.Alias];
            if (included ? entry.Excluded.Remove(calendarId) : entry.Excluded.Add(calendarId))
            {
                if (!included)
                    entry.Revisions[calendarId] = Guid.NewGuid();
            }
            return Task.FromResult(true);
        }
    }

    public Task<CalendarWriteResult> MarkSyncedAsync(CalendarConnection connection, CalendarJobFence fence, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var result = Check([connection], fence);
            if (result == CalendarWriteResult.Saved)
                _connections[connection.Alias] = _connections[connection.Alias] with { SyncedAt = _clock.GetUtcNow() };
            return Task.FromResult(result);
        }
    }

    public Task InvalidateCacheAsync(CalendarConnection connection, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (connection == Current(connection.Alias))
            {
                var entry = _connections[connection.Alias];
                _connections[connection.Alias] = entry with
                {
                    Connection = entry.Connection with { Generation = NextGeneration(connection.Alias) }
                };
            }
        }
        return Task.CompletedTask;
    }

    public Task<CalendarWriteResult> SavePlanAsync(CalendarSealedPlan plan, IReadOnlyCollection<CalendarConnection> connections,
        CalendarJobFence fence, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var result = Check(connections, fence);
            if (result == CalendarWriteResult.Saved)
                _plans[plan.PreviewId] = plan with { OwnerId = ownerId };
            return Task.FromResult(result);
        }
    }

    public Task<CalendarSealedPlan?> ReadCompletedPlanAsync(Guid previewId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
            return Task.FromResult(_completed.Contains(previewId) ? _plans.GetValueOrDefault(previewId) : null);
    }

    public Task<CalendarWriteHold> HoldWriteAsync(IReadOnlyCollection<CalendarConnection> connections, CalendarJobFence fence,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        CalendarWriteResult result;
        lock (_gate)
            result = Check(connections, fence);
        Interlocked.Increment(ref _holds);
        return Task.FromResult(new CalendarWriteHold(result, () =>
        {
            Interlocked.Decrement(ref _holds);
            return ValueTask.CompletedTask;
        }));
    }

    private CalendarWriteResult Check(IEnumerable<CalendarConnection> connections, CalendarJobFence fence) =>
        fence.OwnerId != ownerId || _lostLeases.Contains(fence.JobId) ? CalendarWriteResult.LeaseLost
        : connections.Any(connection => connection != Current(connection.Alias)) ? CalendarWriteResult.ConnectionChanged
        : CalendarWriteResult.Saved;

    private long NextGeneration(string alias)
    {
        var generation = _nextGenerations.GetValueOrDefault(alias);
        _nextGenerations[alias] = generation + 1;
        return generation;
    }

    private CalendarConnection? Current(string alias) => _connections.GetValueOrDefault(alias)?.Connection;

    private static CalendarConnectionSettings Settings(Entry entry) => new(entry.Connection, entry.DisplayName, entry.Provider,
        new HashSet<string>(entry.Excluded, StringComparer.Ordinal), new Dictionary<string, Guid>(entry.Revisions, StringComparer.Ordinal),
        entry.SyncedAt);

    private sealed record Entry(CalendarConnection Connection, string DisplayName, string Provider)
    {
        public HashSet<string> Excluded { get; init; } = new(StringComparer.Ordinal);
        public Dictionary<string, Guid> Revisions { get; init; } = new(StringComparer.Ordinal);
        public DateTimeOffset? SyncedAt { get; init; }
    }
}
