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
            .AddCalendarAgentTools()
            .AddCalendarSync()
            .AddCalendarChangePlans()
            .AddCalendarChangeSafety()
            .AddCalendarChangeJobs();
    }
}
