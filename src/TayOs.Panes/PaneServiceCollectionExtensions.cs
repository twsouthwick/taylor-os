using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace TayOs.Components.Panes;

public static class PaneServiceCollectionExtensions
{
    public static IServiceCollection AddPaneView<TPane>(this IServiceCollection services)
        where TPane : class, IPaneView
    {
        services.TryAddScoped<PaneViewManager>();
        services.TryAddScoped<PaneRoutes>();
        services.TryAddScoped<PageBlockCatalog>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IPaneView, TPane>());
        return services;
    }

    public static IServiceCollection AddSettingsSection<TSection>(this IServiceCollection services)
        where TSection : class, ISettingsSection
    {
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ISettingsSection, TSection>());
        return services;
    }

    /// <summary>Registers a scoped handler for one card action verb. Verbs without a handler render disabled.</summary>
    public static IServiceCollection AddCardActionHandler<THandler>(this IServiceCollection services)
        where THandler : class, TayOs.Cards.ICardActionHandler
    {
        services.TryAddEnumerable(ServiceDescriptor.Scoped<TayOs.Cards.ICardActionHandler, THandler>());
        return services;
    }
}
