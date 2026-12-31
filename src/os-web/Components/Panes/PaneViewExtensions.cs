using Microsoft.Extensions.DependencyInjection;
using TayOs.Components.Panes.Accounts;
using TayOs.Components.Panes.Agents;
using TayOs.Components.Panes.Calendar;
using TayOs.Components.Panes.Home;
using TayOs.Components.Panes.Mail;
using TayOs.Components.Panes.Media;
using TayOs.Components.Panes.Photos;
using TayOs.Components.Panes.Messages;
using TayOs.Components.Panes.News;
using TayOs.Components.Panes.Onboarding;
using TayOs.Components.Panes.Settings;
using TayOs.Components.Panes.Ski;
using TayOs.Components.Panes.Tasks;
using TayOs.Components.Panes.Today;
using TayOs.Components.Panes.Traffic;
using TayOs.Components.Panes.Weather;
using TayOs.Models;
using TayOs.Services;

namespace TayOs.Components.Panes;

internal static class PaneViewExtensions
{
    // Pane adapters wrap the user links so they bind to the final decorated capabilities.
    private const int PaneBindingOrder = -100;

    internal static ITayOsBuilder AddPaneInputLinks(this ITayOsBuilder builder) => builder
        // Today and Newspaper are the starter templates every owner gets as pages on first use.
        .AddPageTemplate(TodayPaneView.PageTemplate)
        .AddPageTemplate(NewspaperPaneView.PageTemplate)
        .AddFeatureProvider<IUserFeatureContext, ConnectedAccountAccessGaps.Link>()
        .AddFeatureProvider<IUserFeatureContext, AccountsPaneInputs.Link>(PaneBindingOrder)
        .AddFeatureProvider<IUserFeatureContext, CalendarPaneInputs.Link>(PaneBindingOrder)
        .AddFeatureProvider<IUserFeatureContext, TasksPaneInputs.Link>(PaneBindingOrder)
        .AddFeatureProvider<IUserFeatureContext, HomePaneInputs.Link>(PaneBindingOrder)
        .AddFeatureProvider<IUserFeatureContext, MediaPaneInputs.Link>(PaneBindingOrder)
        .AddFeatureProvider<IUserFeatureContext, PhotosPaneInputs.Link>(PaneBindingOrder)
        .AddFeatureProvider<IUserFeatureContext, MailPaneInputs.Link>(PaneBindingOrder)
        .AddFeatureProvider<IUserFeatureContext, MessagesPaneInputs.Link>(PaneBindingOrder)
        .AddFeatureProvider<IUserFeatureContext, NewsPaneInputs.Link>(PaneBindingOrder)
        .AddFeatureProvider<IUserFeatureContext, TodayPaneInputs.Link>(PaneBindingOrder)
        .AddFeatureProvider<IUserFeatureContext, WeatherPaneInputs.Link>(PaneBindingOrder)
        .AddFeatureProvider<IUserFeatureContext, TrafficPaneInputs.Link>(PaneBindingOrder)
        .AddFeatureProvider<IUserFeatureContext, SkiPaneInputs.Link>(PaneBindingOrder)
        .AddFeatureProvider<IUserFeatureContext, AgentsPaneInputs.Link>(PaneBindingOrder)
        .AddFeatureProvider<IUserFeatureContext, CardImageCache.Link>();

    /// <summary>Whether a module registered <paramref name="kind"/>, so the host knows to add its pane.</summary>
    internal static bool HasJob(this IServiceCollection services, JobKind kind) =>
        services.Any(service => !service.IsKeyedService && service.ImplementationInstance is JobRegistration job && job.Kind == kind);

    public static IServiceCollection AddPaneViews(this IServiceCollection services)
    {
        return services.AddSharedPaneInputs()
            .AddTodayPaneInputs().AddPaneView<TodayPaneView>().AddPaneView<NewspaperPaneView>().AddPaneView<CustomPagePaneView>()
            .AddPaneView<OnboardingPaneView>()
            .AddAccountsPaneInputs()
            .AddWeatherPaneInputs()
            .AddTrafficPaneInputs()
            .AddSkiPaneInputs()
            .AddCalendarPaneInputs()
            .AddTasksPaneInputs()
            .AddHomePaneInputs()
            .AddMediaPaneInputs()
            .AddPhotosPaneInputs()
            .AddMailPaneInputs()
            .AddNewsPaneInputs()
            .AddMessagesPaneInputs()
            .AddAgentsPaneInputs()
            .AddPaneView<Workstreams.TasksPaneView>()
            .AddPaneView<ConnectionsPaneView>()
            .AddPaneView<PagesPaneView>()
            .AddSettingsPaneInputs();
    }
}
