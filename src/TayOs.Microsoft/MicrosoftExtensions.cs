using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Plugins;

namespace TayOs.Providers.Microsoft;

public static class MicrosoftExtensions
{
    internal const string CalendarClientName = "GraphCalendarProvider";
    internal const string CalendarWriteClientName = "GraphCalendarChanges";

    extension(ITayOsBuilder tayOs)
    {
        public ITayOsBuilder AddMicrosoft()
        {
            if (tayOs.AccountProviders.Any(provider => provider.Kind.Id == ConnectedAccountProviders.Graph))
            {
                return tayOs;
            }
            var services = tayOs.Builder.Services;
            services.TryAddKeyedSingleton<IMailboxCleanupWriter, GraphMailboxCleanupWriter>(ConnectedAccountProviders.Graph);
            // Calendar writes are sent once: no resilience retries, no redirects, and their own 25-second budget.
            services.AddHttpClient(CalendarWriteClientName, client => client.Timeout = TimeSpan.FromSeconds(25))
                .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
                .RemoveAllLoggers();
            // Mail.ReadWrite never sends (Mail.Send); only the explicit enable-cleanup flow requests it.
            return tayOs.AddAccountProvider<GraphAccountProvider>(GraphAccountProvider.ProviderKind, GraphAccountProvider.ReadConfiguration)
                .AddAccountScopes(ConnectedAccountProviders.Graph, ConnectedAccountCapabilities.Mail,
                    ConnectedAccountScopeUse.Required, null, GraphAccountProvider.MailReadScope)
                .AddAccountScopes(ConnectedAccountProviders.Graph, ConnectedAccountCapabilities.Mail,
                    ConnectedAccountScopeUse.Cleanup, typeof(IMailMoveFeature), GraphAccountProvider.MailCleanupScope)
                .AddAccountScopes(ConnectedAccountProviders.Graph, ConnectedAccountCapabilities.Calendar,
                    ConnectedAccountScopeUse.Optional, typeof(ICalendarReadFeature), GraphAccountProvider.CalendarReadScope)
                .AddAccountScopes(ConnectedAccountProviders.Graph, ConnectedAccountCapabilities.Calendar,
                    ConnectedAccountScopeUse.Optional, typeof(ICalendarWriteFeature), GraphAccountProvider.CalendarWriteScope)
                .AddProviderHttpClient(CalendarClientName);
        }
    }
}
