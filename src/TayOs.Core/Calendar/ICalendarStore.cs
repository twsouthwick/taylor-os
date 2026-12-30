namespace TayOs.Calendar;

/// <summary>The connection revision and cache generation that a calendar read or change was made under.</summary>
public sealed record CalendarConnection(string Alias, Guid Revision, long Generation);

/// <summary>
/// The job attempt that must still hold its lease when a calendar write is saved or sent.
/// The owner identifies the lease to check; it does not select whose store is written.
/// </summary>
public sealed record CalendarJobFence(Guid OwnerId, Guid JobId, Guid? LeaseToken);

public enum CalendarWriteResult { Saved, LeaseLost, ConnectionChanged }

/// <summary>A connection with calendar read access, with its saved calendar selection and last successful refresh.</summary>
/// <param name="SelectionRevisions">Each excluded calendar's latest exclusion, which revokes earlier agent grants for it.</param>
public sealed record CalendarConnectionSettings(CalendarConnection Connection, string DisplayName, string Provider,
    IReadOnlySet<string> Excluded, IReadOnlyDictionary<string, Guid> SelectionRevisions, DateTimeOffset? SyncedAt);

/// <summary>A saved change preview. The store keeps the sealed plan without reading it.</summary>
public sealed record CalendarSealedPlan(Guid OwnerId, Guid PreviewId, string ConnectionAlias, DateTimeOffset Expires,
    byte[] ProtectedPlan);

/// <summary>
/// The owner lock held while a reviewed change is sent to a provider. <see cref="Result"/> is
/// <see cref="CalendarWriteResult.Saved"/> when the lease and connections were current under the lock.
/// </summary>
public sealed class CalendarWriteHold(CalendarWriteResult result, Func<ValueTask> release) : IAsyncDisposable
{
    private Func<ValueTask>? _release = release;

    public CalendarWriteResult Result => result;

    public ValueTask DisposeAsync() => Interlocked.Exchange(ref _release, null)?.Invoke() ?? ValueTask.CompletedTask;
}

/// <summary>Calendar settings and change preview persistence for the current owner. It never writes to a provider.</summary>
public interface ICalendarStore
{
    /// <summary>Connections with calendar read access, by display name, optionally limited to <paramref name="providerIds"/>.</summary>
    Task<IReadOnlyList<CalendarConnectionSettings>> ReadSettingsAsync(IReadOnlyCollection<string>? providerIds, CancellationToken ct);

    Task<CalendarConnectionSettings?> ReadSettingsAsync(string alias, CancellationToken ct);

    /// <summary>The connection's current revision, or null when it is gone or lacks calendar read access.</summary>
    Task<CalendarConnection?> ReadConnectionAsync(string alias, CancellationToken ct);

    /// <summary>Includes or excludes a calendar. Returns false, saving nothing, when the connection changed.</summary>
    Task<bool> SetIncludedAsync(CalendarConnection connection, string calendarId, bool included, CancellationToken ct);

    /// <summary>Records a successful refresh while the attempt holds its lease and the connection is unchanged.</summary>
    Task<CalendarWriteResult> MarkSyncedAsync(CalendarConnection connection, CalendarJobFence fence, CancellationToken ct);

    /// <summary>Makes the connection's cached agenda unreachable, unless the connection already changed.</summary>
    Task InvalidateCacheAsync(CalendarConnection connection, CancellationToken ct);

    /// <summary>Saves a preview while the attempt holds its lease and every connection it read is unchanged.</summary>
    Task<CalendarWriteResult> SavePlanAsync(CalendarSealedPlan plan, IReadOnlyCollection<CalendarConnection> connections,
        CalendarJobFence fence, CancellationToken ct);

    /// <summary>The preview saved by a completed preview job, or null.</summary>
    Task<CalendarSealedPlan?> ReadCompletedPlanAsync(Guid previewId, CancellationToken ct);

    /// <summary>
    /// Locks the owner, so a reconnect or disconnect can't replace a grant mid-write, then checks the attempt's lease
    /// without locking its row and that every connection is unchanged. Dispose the hold after the provider request.
    /// </summary>
    Task<CalendarWriteHold> HoldWriteAsync(IReadOnlyCollection<CalendarConnection> connections, CalendarJobFence fence,
        CancellationToken ct);
}
