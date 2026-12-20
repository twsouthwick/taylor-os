using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Plugins;

namespace TayOs.Google;

public static class GoogleExtensions
{
    internal const string CalendarClientName = "GoogleCalendarProvider";

    extension(ITayOsBuilder tayOs)
    {
        public ITayOsBuilder AddGoogle()
        {
            if (tayOs.AccountProviders.Any(provider => provider.Kind.Id == ConnectedAccountProviders.Google))
            {
                return tayOs;
            }
            tayOs.Builder.Services.TryAddKeyedSingleton<IMailboxCleanupWriter, GmailMailboxCleanupWriter>(ConnectedAccountProviders.Google);
            return tayOs.AddAccountProvider<GoogleAccountProvider>(GoogleAccountProvider.ProviderKind, GoogleAccountProvider.ReadConfiguration)
                .AddAccountScopes(ConnectedAccountProviders.Google, ConnectedAccountCapabilities.Mail,
                    ConnectedAccountScopeUse.Required, null, GoogleAccountProvider.MailReadScope)
                .AddAccountScopes(ConnectedAccountProviders.Google, ConnectedAccountCapabilities.Mail,
                    ConnectedAccountScopeUse.Cleanup, typeof(IMailMoveFeature), GoogleAccountProvider.MailCleanupScope)
                .AddAccountScopes(ConnectedAccountProviders.Google, ConnectedAccountCapabilities.Calendar,
                    ConnectedAccountScopeUse.Optional, typeof(ICalendarReadFeature), GoogleAccountProvider.CalendarReadScope)
                .AddProviderHttpClient(CalendarClientName);
        }
    }
}
