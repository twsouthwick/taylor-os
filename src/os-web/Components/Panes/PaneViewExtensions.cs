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
    public static IServiceCollection AddPaneViews(this IServiceCollection services)
    {
        return services.AddSharedPaneInputs()
            .AddTodayPaneInputs().AddPaneView<TodayPaneView>()
            .AddWeatherPaneInputs()
            .AddCalendarPaneInputs()
            .AddMailPaneInputs()
            .AddNewsPaneInputs()
            .AddMessagesPaneInputs()
            .AddPaneView<AgentRunsPaneView>()
            .AddCopilotSessionsPaneInputs()
            .AddPaneView<CopilotSessionsPaneView>()
            .AddPaneView<TasksPaneView>()
            .AddAccountsPaneInputs()
            .AddPaneView<AccountsPaneView>();
    }
}
