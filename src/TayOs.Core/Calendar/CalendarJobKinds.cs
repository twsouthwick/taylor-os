using TayOs.Models;

namespace TayOs.Calendar;

/// <summary>The well-known calendar job kinds and change topic. Their names are stored, so they never change.</summary>
public static class CalendarJobKinds
{
    private static readonly JobKind SyncCalendarKind = new("SyncCalendar");
    private static readonly JobKind PreviewCalendarChangesKind = new("PreviewCalendarChanges");
    private static readonly JobKind ApplyCalendarChangesKind = new("ApplyCalendarChanges");

    extension(JobKind)
    {
        public static JobKind SyncCalendar => SyncCalendarKind;
        public static JobKind PreviewCalendarChanges => PreviewCalendarChangesKind;
        public static JobKind ApplyCalendarChanges => ApplyCalendarChangesKind;
    }

    extension(ChangeTopic)
    {
        /// <summary>Cached calendar changes, optionally for one connection.</summary>
        public static ChangeTopic Calendar(string? alias = null) => new("calendar", alias);
    }
}
