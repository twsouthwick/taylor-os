using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace TayOs.Components;

internal static class PaneViewExtensions
{
    public static IServiceCollection AddPaneViews(this IServiceCollection services) =>
        services
            .AddPaneView<TodayPaneView>()
            .AddPaneView<OverviewPaneView>()
            .AddPaneView<MailPaneView>()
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
