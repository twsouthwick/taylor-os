using TayOs.Plugins;

using TayOs.Services;

namespace TayOs.Calendar;

public static class CalendarModule
{
    extension(ITayOsBuilder builder)
    {
        public ITayOsBuilder AddCalendar() => builder
            .AddCalendarModel()
            .AddCalendarUser()
            .AddTodayAccountSource<ICalendarReadFeature>()
            .AddTodayPaperContributor<CalendarPaperContributor>()
            .AddCalendarAgentTools()
            .AddCalendarSync()
            .AddRetentionPolicy<CalendarRetention>()
            .AddCalendarChangeJobs();
    }
}
