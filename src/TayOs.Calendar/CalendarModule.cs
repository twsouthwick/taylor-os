using TayOs.Plugins;

namespace TayOs.Calendar;

public static class CalendarModule
{
    extension(ITayOsBuilder builder)
    {
        public ITayOsBuilder AddCalendar() => builder
            .AddCalendarModel()
            .AddCalendarStore()
            .AddCalendarAgenda()
            .AddCalendarAgendaCache()
            .AddCalendarSync()
            .AddCalendarChangePlans()
            .AddCalendarChangeSafety()
            .AddCalendarChangeJobs();
    }
}
