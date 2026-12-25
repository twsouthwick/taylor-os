using Microsoft.Extensions.DependencyInjection;
using TayOs.Components.Panes.Accounts;
using TayOs.Components.Panes.AgentRuns;
using TayOs.Components.Panes.Appearance;
using TayOs.Components.Panes.Calendar;
using TayOs.Components.Panes.CopilotSessions;
using TayOs.Components.Panes.Mail;
using TayOs.Components.Panes.Messages;
using TayOs.Components.Panes.News;
using TayOs.Components.Panes.Providers;
using TayOs.Components.Panes.Tasks;
using TayOs.Components.Panes.Today;
using TayOs.Components.Panes.Weather;

namespace TayOs.Components.Panes;

internal static class PaneViewExtensions
{
    public static IServiceCollection AddPaneViews(this IServiceCollection services)
    {
        return services.AddSharedPaneInputs()
            .AddTodayPaneInputs().AddPaneView<TodayPaneView>()
            .AddAccountsPaneInputs()
            .AddSettingsSection<ProvidersSection>()
            .AddWeatherPaneInputs()
            .AddCalendarPaneInputs()
            .AddTasksPaneInputs()
            .AddMailPaneInputs()
            .AddNewsPaneInputs()
            .AddMessagesPaneInputs()
            .AddAgentRunsPaneInputs()
            .AddCopilotSessionsPaneInputs()
            .AddPaneView<CopilotSessionsPaneView>()
            .AddPaneView<Workstreams.TasksPaneView>()
            .AddAppearancePaneInputs()
            .AddPaneView<SettingsPaneView>();
    }
}
