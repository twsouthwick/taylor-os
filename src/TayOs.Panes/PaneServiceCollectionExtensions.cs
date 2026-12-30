using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Cards;

namespace TayOs.Components.Panes;

public static class PaneServiceCollectionExtensions
{
    public static IServiceCollection AddPaneView<TPane>(this IServiceCollection services)
        where TPane : class, IPaneView
    {
        services.AddCardActionHandlerResolver();
        services.TryAddScoped<PaneViewManager>();
        services.TryAddScoped<PaneRoutes>();
        services.TryAddScoped<PageBlockCatalog>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IPaneView, TPane>());
        return services;
    }

    public static IServiceCollection AddSettingsSection<TSection>(this IServiceCollection services)
        where TSection : class, ISettingsSection
    {
        services.AddCardActionHandlerResolver();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ISettingsSection, TSection>());
        return services;
    }

    /// <summary>Registers a scoped handler for one card action verb. Verbs without a handler render disabled.</summary>
    public static IServiceCollection AddCardActionHandler<THandler>(this IServiceCollection services)
        where THandler : class, ICardActionHandler
    {
        services.AddCardActionHandlerResolver();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ICardActionHandler, THandler>());
        return services;
    }

    /// <summary>Registers card action resolution for panes rendered directly rather than by a pane view.</summary>
    public static IServiceCollection AddCardActionHandlerResolver(this IServiceCollection services)
    {
        services.TryAddTransient<ICardActionHandlerResolver, CardActionHandlerResolver>();
        return services;
    }
}

/// <summary>Finds a card action handler by its registered verb, or returns null for an unregistered verb.</summary>
public interface ICardActionHandlerResolver
{
    ICardActionHandler? Find(string verb);
}

internal sealed class CardActionHandlerResolver(IServiceProvider services) : ICardActionHandlerResolver
{
    private IReadOnlyDictionary<string, ICardActionHandler>? _handlers;

    public ICardActionHandler? Find(string verb) =>
        (_handlers ??= services.GetServices<ICardActionHandler>().ToDictionary(handler => handler.Verb, StringComparer.Ordinal))
            .GetValueOrDefault(verb);
}
