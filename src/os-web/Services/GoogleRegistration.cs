using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Google;

namespace TayOs.Services;

internal static class GoogleRegistration
{
    internal const string CalendarClientName = "GoogleCalendarProvider";

    internal static IServiceCollection AddTayOsGoogle(this IServiceCollection services, ConnectedAccountSettings settings)
    {
        if (settings.Find(ConnectedAccountProviders.Google) is null)
        {
            return services;
        }

        SyncCalendarJobHandler.AddReadResilience(services.AddHttpClient(CalendarClientName));
        services.TryAddKeyedSingleton<IMailboxCleanupWriter, GmailMailboxCleanupWriter>(ConnectedAccountProviders.Google);
        services.TryAddKeyedSingleton<IAccountProvider>(ConnectedAccountProviders.Google, (_, _) => CreateProvider());
        return services;
    }

    internal static GoogleAccountProvider CreateProvider() => new(
        services => services.GetRequiredService<IHttpClientFactory>().CreateClient(CalendarClientName),
        services => services.GetKeyedService<IMailboxCleanupWriter>(ConnectedAccountProviders.Google),
        InboxConversationReader.HtmlText);
}
