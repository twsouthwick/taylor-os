using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Providers.Microsoft;

namespace TayOs.Services;

internal static class MicrosoftRegistration
{
    internal static IServiceCollection AddTayOsMicrosoft(this IServiceCollection services, ConnectedAccountSettings settings)
    {
        if (settings.Find(ConnectedAccountProviders.Graph) is not { } registration)
        {
            return services;
        }

        SyncCalendarJobHandler.AddReadResilience(services.AddHttpClient(nameof(GraphCalendarProvider))
            .AddTypedClient((client, _) => new GraphCalendarProvider(client, registration.Provider.ClientId)));
        services.AddHttpClient<GraphCalendarChanges>(client => client.Timeout = TimeSpan.FromSeconds(25))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
            .RemoveAllLoggers();
        services.TryAddKeyedSingleton<IMailboxCleanupWriter, GraphMailboxCleanupWriter>(ConnectedAccountProviders.Graph);
        services.TryAddKeyedSingleton<IAccountProvider>(ConnectedAccountProviders.Graph,
            (provider, _) => CreateProvider(provider.GetRequiredService<TimeProvider>()));
        return services;
    }

    internal static GraphAccountProvider CreateProvider(TimeProvider time) => new(time,
        services => services.GetService<GraphCalendarProvider>(),
        services => services.GetService<GraphCalendarChanges>(),
        services => services.GetKeyedService<IMailboxCleanupWriter>(ConnectedAccountProviders.Graph),
        InboxConversationReader.HtmlText);
}
