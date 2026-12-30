using TayOs.Models;
using TayOs.Services;

namespace TayOs.Today;

/// <summary>Builds the handed user's Today Paper straight from their saved mail, calendar and News sources.</summary>
public interface ITodayPaperSource
{
    Task<TodayPaperEdition> ReadAsync(ITayOsUser user, TimeZoneInfo zone, string? zoneNotice, CancellationToken ct);
}

/// <summary>The owner's latest curated edition and their latest curation request.</summary>
public sealed record TodayPaperCurationState(TodayPaperEdition? Completed, TodayPaperCurationStatus? Latest);

public sealed record TodayPaperCurationStatus(WorkItemStatus Status, string Message, DateTimeOffset UpdatedAt)
{
    public bool IsActive => Status is WorkItemStatus.Queued or WorkItemStatus.Running;
}

/// <summary>Reads and queues Copilot's curation of the handed user's Today Paper.</summary>
public interface ITodayPaperCurations
{
    Task<TodayPaperCurationState> ReadAsync(ITayOsUser user, CancellationToken ct);
    Task QueueAsync(ITayOsUser user, TimeZoneInfo zone, CancellationToken ct);

    /// <summary>Queues the scheduled curation of one local edition date. Repeating it for the same date is acknowledged as the first.</summary>
    Task QueueDailyAsync(ITayOsUser user, TimeZoneInfo zone, DateOnly editionDate, CancellationToken ct);
}

/// <summary>The handed user's daily curation schedule, as the Today Paper page reads and changes it.</summary>
public interface ITodayPaperSchedule
{
    Task<TodayPaperScheduleSettings?> ReadAsync(ITayOsUser user, CancellationToken ct);
    Task<TodayPaperScheduleSettings> SaveAsync(ITayOsUser user, bool enabled, TimeOnly localTime, string timeZoneId, CancellationToken ct);
}

/// <summary>
/// Finds the owners whose daily Today Paper curation is due. It reads across owners, so it runs outside any owner's scope
/// and returns only owner IDs; each schedule is read again in its owner's scope.
/// </summary>
public interface ITodayPaperDueOwners
{
    /// <summary>Owners whose schedule is enabled and was due at or before <paramref name="now"/>.</summary>
    Task<IReadOnlyList<Guid>> ListAsync(DateTimeOffset now, CancellationToken ct);
}

/// <summary>The handed user's daily curation schedule, as the scheduler reads and advances it on each tick.</summary>
public interface ITodayPaperScheduleStore
{
    Task<TodayPaperScheduleSettings?> ReadAsync(ITayOsUser user, CancellationToken ct);

    /// <summary>
    /// Records a handled tick. It returns false, and changes nothing, when the owner paused the schedule or changed its
    /// time, zone or next run since <paramref name="handled"/> was read.
    /// </summary>
    Task<bool> RecordTickAsync(ITayOsUser user, TodayPaperScheduleSettings handled, TodayPaperScheduleTick tick, CancellationToken ct);
}
