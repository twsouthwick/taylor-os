using TayOs.Models;

namespace TayOs.Calendar;

public static class CalendarJobs
{
    public static JobKind Sync => CalendarJobKinds.SyncCalendar;

    /// <summary>The job result section with the deadline for confirming a preview that has changes.</summary>
    public const string PreviewExpiresSection = "CalendarPreviewExpires";
}

public sealed record CalendarPreviewInfo(DateTimeOffset Expires);

/// <summary>The well-known calendar job kinds. Their names are stored, so they never change.</summary>
public static class CalendarJobKinds
{
    public static JobKind SyncCalendar { get; } = new("SyncCalendar");
    public static JobKind PreviewCalendarChanges { get; } = new("PreviewCalendarChanges");
    public static JobKind ApplyCalendarChanges { get; } = new("ApplyCalendarChanges");
}

public static class CalendarChangeTopics
{
    /// <summary>Cached calendar changes, optionally for one connection.</summary>
    public static ChangeTopic Calendar(string? alias = null) => CalendarTopics.Calendar(alias);
}

public static class CalendarTopics
{
    /// <summary>Cached calendar changes, optionally for one connection.</summary>
    public static ChangeTopic Calendar(string? alias = null) => new("calendar", alias);
}
