using Microsoft.Extensions.DependencyInjection;
using TayOs.Components.Panes.Accounts;
using TayOs.Components.Panes.AgentRuns;
using TayOs.Components.Panes.Calendar;
using TayOs.Components.Panes.CopilotSessions;
using TayOs.Components.Panes.Mail;
using TayOs.Components.Panes.Messages;
using TayOs.Components.Panes.News;
using TayOs.Components.Panes.Today;
using TayOs.Components.Panes.Weather;
using TayOs.Components.Panes.Workstreams;

namespace TayOs.Components.Panes;

internal static class PaneViewExtensions
{
    public static IServiceCollection AddPaneViews(this IServiceCollection services, bool includeMail = true, bool includeCalendar = true,
        bool includeWeather = false, bool includeNews = true, bool includeAgents = true)
    {
        services.AddSharedPaneInputs();
        services.AddTodayPaneInputs(includeMail, includeCalendar, includeNews).AddPaneView<TodayPaneView>();
        if (includeWeather)
            services.AddWeatherPaneInputs().AddPaneView<WeatherPaneView>();
        if (includeCalendar)
            services.AddCalendarPaneInputs().AddPaneView<CalendarPaneView>();
        if (includeMail)
            services.AddMailPaneInputs().AddPaneView<MailPaneView>();
        if (includeNews)
            services.AddNewsPaneInputs().AddPaneView<NewsPaneView>();
        if (includeMail)
            services.AddMessagesPaneInputs().AddPaneView<MessagesPaneView>();
        if (includeAgents)
            services.AddPaneView<AgentRunsPaneView>();
        return services
            .AddCopilotSessionsPaneInputs()
            .AddPaneView<CopilotSessionsPaneView>()
            .AddPaneView<TasksPaneView>()
            .AddAccountsPaneInputs()
            .AddPaneView<AccountsPaneView>();
    }
}
