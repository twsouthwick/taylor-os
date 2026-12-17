using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Components.Panes.Accounts;
using TayOs.Components.Panes.Mail;
using TayOs.Components.Panes.News;
using TayOs.Components.Panes.Overview;
using TayOs.Components.Panes.Today;
using TayOs.Components.Panes.Workstreams;

namespace TayOs.Components.Panes;

internal static class PaneViewExtensions
{
    public static IServiceCollection AddPaneViews(this IServiceCollection services) =>
        services
            .AddPaneView<TodayPaneView>()
            .AddPaneView<OverviewPaneView>()
            .AddPaneView<MailPaneView>()
            .AddPaneView<NewsPaneView>()
            .AddPaneView<TasksPaneView>()
            .AddPaneView<AccountsPaneView>();

    private static IServiceCollection AddPaneView<TPane>(this IServiceCollection services)
        where TPane : class, IPaneView
    {
        services.TryAddScoped<PaneViewManager>();
        TPane.RegisterServices(services);
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IPaneView, TPane>());
        return services;
    }
}
