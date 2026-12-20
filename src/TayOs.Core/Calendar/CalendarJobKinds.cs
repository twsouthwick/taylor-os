using TayOs.Models;

namespace TayOs.Calendar;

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
    public static ChangeTopic Calendar(string? alias = null) => new("calendar", alias);
}
