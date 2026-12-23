using TayOs.Models;

namespace TayOs.Today;

/// <summary>Builds the current owner's Today Paper straight from their saved mail, calendar and News sources.</summary>
public interface ITodayPaperSource
{
    Task<TodayPaperEdition> ReadAsync(TimeZoneInfo zone, string? zoneNotice, CancellationToken ct);
}

/// <summary>The owner's latest curated edition and their latest curation request.</summary>
public sealed record TodayPaperCurationState(TodayPaperEdition? Completed, TodayPaperCurationStatus? Latest);

public sealed record TodayPaperCurationStatus(WorkItemStatus Status, string Message, DateTimeOffset UpdatedAt)
{
    public bool IsActive => Status is WorkItemStatus.Queued or WorkItemStatus.Running;
}

/// <summary>Reads and queues Copilot's curation of the current owner's Today Paper.</summary>
public interface ITodayPaperCurations
{
    Task<TodayPaperCurationState> ReadAsync(CancellationToken ct);
    Task QueueAsync(TimeZoneInfo zone, CancellationToken ct);

    /// <summary>Queues the scheduled curation of one local edition date. Repeating it for the same date is acknowledged as the first.</summary>
    Task QueueDailyAsync(TimeZoneInfo zone, DateOnly editionDate, CancellationToken ct);
}

/// <summary>The current owner's daily curation schedule, as the Today Paper page reads and changes it.</summary>
public interface ITodayPaperSchedule
{
    Task<TodayPaperScheduleSettings?> ReadAsync(CancellationToken ct);
    Task<TodayPaperScheduleSettings> SaveAsync(bool enabled, TimeOnly localTime, string timeZoneId, CancellationToken ct);
}
