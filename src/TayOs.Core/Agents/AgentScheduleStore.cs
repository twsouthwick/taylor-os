namespace TayOs.Services.Agents;

/// <summary>
/// One saved agent schedule. The Agents module protects <see cref="ProtectedConfiguration"/>; stores keep it opaque.
/// </summary>
public sealed record AgentScheduleRow(Guid Id, int Revision, string AgentId, string? AgentVersion, string CronExpression,
    string TimeZoneId, bool Enabled, string ProtectedConfiguration)
{
    /// <summary>The earliest tick not yet handled, or null while the schedule is paused.</summary>
    public DateTimeOffset? NextDueUtc { get; init; }
    public DateTimeOffset? LastDueUtc { get; init; }
    public DateTimeOffset? LastDispatchedDueUtc { get; init; }

    /// <summary>The execution of the schedule's latest run.</summary>
    public Guid? LastJobId { get; init; }
    public string? LastErrorCode { get; init; }
    public string? LastError { get; init; }
}

/// <summary>
/// The schedules of the user each call names. Writes hold the owner lock that queue admission also takes, so they're
/// ordered against a dispatch.
/// </summary>
public interface IAgentScheduleStore
{
    /// <summary>The user's schedules, ordered by agent ID and then schedule ID.</summary>
    Task<IReadOnlyList<AgentScheduleRow>> ListAsync(ITayOsUser user, CancellationToken ct);

    Task<AgentScheduleRow?> FindAsync(ITayOsUser user, Guid id, CancellationToken ct);

    /// <summary>Adds a schedule with a new ID.</summary>
    Task AddAsync(ITayOsUser user, AgentScheduleRow row, CancellationToken ct);

    /// <summary>
    /// Reads the saved schedule under the owner lock, then saves what <paramref name="change"/> returns for it, keeping
    /// its ID. Returns the saved row, or null when there's no such schedule or <paramref name="change"/> returns null.
    /// An exception from <paramref name="change"/> saves nothing.
    /// </summary>
    Task<AgentScheduleRow?> UpdateAsync(ITayOsUser user, Guid id, Func<AgentScheduleRow, AgentScheduleRow?> change,
        CancellationToken ct);

    /// <summary>Removes the schedule if it's still at <paramref name="expectedRevision"/>. Returns false otherwise.</summary>
    Task<bool> DeleteAsync(ITayOsUser user, Guid id, int expectedRevision, CancellationToken ct);
}

/// <summary>An enabled schedule with a due tick, and its owner.</summary>
public sealed record DueAgentSchedule(Guid OwnerId, Guid ScheduleId);

/// <summary>Finds due schedules across owners. Resolve it in a system scope; only identifiers cross owners.</summary>
public interface IDueAgentSchedules
{
    /// <summary>Up to <paramref name="limit"/> enabled schedules due at <paramref name="now"/>, earliest first.</summary>
    Task<IReadOnlyList<DueAgentSchedule>> ReadDueAsync(DateTimeOffset now, int limit, CancellationToken ct);
}
