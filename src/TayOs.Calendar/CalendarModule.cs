using TayOs.Plugins;

using TayOs.Services;

namespace TayOs.Calendar;

public static class CalendarModule
{
    extension(ITayOsBuilder builder)
    {
        public ITayOsBuilder AddCalendar() => builder
            .AddCalendarModel()
            .AddFeatureProvider<IUserFeatureContext, UserCalendarLink>()
            .AddCalendarAgenda()
            .AddTodayPaperContributor<CalendarPaperContributor>()
            .AddCalendarAgentTools()
            .AddCalendarSync()
            .AddRetentionPolicy<CalendarRetention>()
            .AddCalendarChangeJobs();
    }
}
