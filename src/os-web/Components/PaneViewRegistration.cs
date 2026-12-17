using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace TayOs.Components;

internal static class PaneViewRegistration
{
    public static IServiceCollection AddPaneView<TPane>(this IServiceCollection services)
        where TPane : class, IPaneView
    {
        services.TryAddScoped<PaneViewManager>();
        TPane.RegisterServices(services);
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IPaneView, TPane>());
        return services;
    }
}
