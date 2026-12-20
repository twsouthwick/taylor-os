using Microsoft.Extensions.DependencyInjection;
using TayOs.Components.Panes.Accounts;
using TayOs.Components.Panes.AgentRuns;
using TayOs.Components.Panes.Calendar;
using TayOs.Components.Panes.CopilotSessions;
using TayOs.Components.Panes.Mail;
using TayOs.Components.Panes.Messages;
using TayOs.Components.Panes.News;
using TayOs.Components.Panes.Overview;
using TayOs.Components.Panes.Today;
using TayOs.Components.Panes.Workstreams;

namespace TayOs.Components.Panes;

internal static class PaneViewExtensions
{
    public static IServiceCollection AddPaneViews(this IServiceCollection services) =>
        services
            .AddSharedPaneInputs()
            .AddTodayPaneInputs()
            .AddPaneView<TodayPaneView>()
            .AddCalendarPaneInputs()
            .AddPaneView<CalendarPaneView>()
            .AddPaneView<OverviewPaneView>()
            .AddMailPaneInputs()
            .AddPaneView<MailPaneView>()
            .AddNewsPaneInputs()
            .AddPaneView<NewsPaneView>()
            .AddMessagesPaneInputs()
            .AddPaneView<MessagesPaneView>()
            .AddPaneView<TasksPaneView>()
            .AddAgentRunsPaneInputs()
            .AddPaneView<AgentRunsPaneView>()
            .AddCopilotSessionsPaneInputs()
            .AddPaneView<CopilotSessionsPaneView>()
            .AddAccountsPaneInputs()
            .AddPaneView<AccountsPaneView>();
}
