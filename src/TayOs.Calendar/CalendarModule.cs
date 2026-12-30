using TayOs.Accounts;
using TayOs.Plugins;

using TayOs.Services;

namespace TayOs.Calendar;

public static class CalendarModule
{
    extension(ITayOsBuilder builder)
    {
        public ITayOsBuilder AddCalendar() => builder
            .AddAccountAccessArea(new(CalendarAccountAccess.ReadId, "Read calendar", "See events without changing them.")
                { GroupLabel = "Calendar", WriteId = CalendarAccountAccess.WriteId })
            .AddAccountAccessArea(new(CalendarAccountAccess.WriteId, "Change calendar",
                "See events and create, update or delete them after you approve.")
                { ChoiceLabel = "Read and change", SummaryLabel = "read and change" })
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
