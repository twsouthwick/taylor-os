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
            return tayOs.AddDbModelPlugin<GoogleAccountModel>()
                .AddAccountProvider<GoogleAccountProvider, GoogleAccountRow>(GoogleAccountProvider.ProviderKind,
                    GoogleAccountProvider.ReadConfiguration, GoogleAccountProvider.Metadata)
                .AddAccountScopes(ConnectedAccountProviders.Google, ConnectedAccountAccess.MailRead,
                    [GoogleAccountProvider.MailReadScope], typeof(IInboxChangesFeature), typeof(IMailFoldersFeature), typeof(IConversationFeature),
                    typeof(IMessageBodyFeature),                     typeof(IRawMessageFeature), typeof(IMessageLinkFeature))
                .AddAccountScopes(ConnectedAccountProviders.Google, ConnectedAccountAccess.MailWrite,
                    [GoogleAccountProvider.MailCleanupScope], typeof(IMailMoveFeature))
                .AddAccountScopes(ConnectedAccountProviders.Google, ConnectedAccountAccess.CalendarRead,
                    [GoogleAccountProvider.CalendarReadScope], typeof(ICalendarReadFeature))
                .AddFeatureProvider<IAccountFeatureContext, GoogleAccountFeatures>()
                .AddProviderHttpClient(CalendarClientName);
        }
    }
}
