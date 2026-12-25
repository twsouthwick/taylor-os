using Microsoft.Extensions.DependencyInjection;
using TayOs.Components.Panes.Accounts;
using TayOs.Components.Panes.AgentRuns;
using TayOs.Components.Panes.Appearance;
using TayOs.Components.Panes.Calendar;
using TayOs.Components.Panes.CopilotSessions;
using TayOs.Components.Panes.Mail;
using TayOs.Components.Panes.Messages;
using TayOs.Components.Panes.News;
using TayOs.Components.Panes.Tasks;
using TayOs.Components.Panes.Today;
using TayOs.Components.Panes.Weather;
using TayOs.Services;

namespace TayOs.Components.Panes;

internal static class PaneViewExtensions
{
    internal static ITayOsBuilder AddPaneInputLinks(this ITayOsBuilder builder) => builder
        .AddFeatureProvider<IUserFeatureContext, AccountsPaneInputs.Link>()
        .AddFeatureProvider<IUserFeatureContext, CalendarPaneInputs.Link>()
        .AddFeatureProvider<IUserFeatureContext, TasksPaneInputs.Link>()
        .AddFeatureProvider<IUserFeatureContext, MailPaneInputs.Link>()
        .AddFeatureProvider<IUserFeatureContext, MessagesPaneInputs.Link>()
        .AddFeatureProvider<IUserFeatureContext, NewsPaneInputs.Link>()
        .AddFeatureProvider<IUserFeatureContext, TodayPaneInputs.Link>()
        .AddFeatureProvider<IUserFeatureContext, WeatherPaneInputs.Link>()
        .AddFeatureProvider<IUserFeatureContext, CopilotSessionsPaneInputs.Link>()
        .AddFeatureProvider<IUserFeatureContext, CardImageCache.Link>();

    public static IServiceCollection AddPaneViews(this IServiceCollection services)
    {
        return services.AddSharedPaneInputs()
            .AddTodayPaneInputs().AddPaneView<TodayPaneView>()
            .AddAccountsPaneInputs()
            .AddWeatherPaneInputs()
            .AddCalendarPaneInputs()
            .AddTasksPaneInputs()
            .AddMailPaneInputs()
            .AddNewsPaneInputs()
            .AddMessagesPaneInputs()
            .AddAgentRunsPaneInputs()
            .AddPaneView<CopilotSessionsPaneView>()
            .AddPaneView<Workstreams.TasksPaneView>()
            .AddAppearancePaneInputs()
            .AddPaneView<SettingsPaneView>();
    }
}
