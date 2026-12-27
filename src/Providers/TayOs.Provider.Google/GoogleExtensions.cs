using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Plugins;

namespace TayOs.Provider.Google;

public static class GoogleExtensions
{
    internal const string CalendarClientName = "GoogleCalendarProvider";
    internal const string TasksClientName = "GoogleTasksProvider";
    internal const string TasksWriteClientName = "GoogleTasksChanges";

    extension(ITayOsBuilder tayOs)
    {
        public ITayOsBuilder AddGoogle()
        {
            if (tayOs.AccountProviders.Any(provider => provider.Kind.Id == ConnectedAccountProviders.Google))
            {
                return tayOs;
            }
            var services = tayOs.Builder.Services;
            services.TryAddKeyedSingleton<IMailboxCleanupWriter, GmailMailboxCleanupWriter>(ConnectedAccountProviders.Google);
            // Tasks writes are sent once: no resilience retries, no redirects, and their own 25-second budget.
            services.AddHttpClient(TasksWriteClientName, client => client.Timeout = TimeSpan.FromSeconds(25))
                .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
                .RemoveAllLoggers();
            return tayOs.AddDbModelPlugin<GoogleAccountModel>()
                .AddAccountProvider<GoogleAccountProvider, GoogleAccountRow>(GoogleAccountProvider.ProviderKind,
                    GoogleAccountProvider.ReadConfiguration, "Gmail, Google Calendar, and Google Tasks.",
                    [typeof(IInboxChangesFeature), typeof(IMailFoldersFeature), typeof(IConversationFeature),
                        typeof(IMessageBodyFeature), typeof(IRawMessageFeature), typeof(IMessageLinkFeature), typeof(IMailMoveFeature),
                        typeof(ICalendarReadFeature), typeof(ITaskReadFeature), typeof(ITaskWriteFeature)],
                    GoogleAccountProvider.Metadata)
                .AddAccountScopes(ConnectedAccountProviders.Google, ConnectedAccountAccess.MailRead,
                    [GoogleAccountProvider.MailReadScope], typeof(IInboxChangesFeature), typeof(IMailFoldersFeature), typeof(IConversationFeature),
                    typeof(IMessageBodyFeature),                     typeof(IRawMessageFeature), typeof(IMessageLinkFeature))
                .AddAccountScopes(ConnectedAccountProviders.Google, ConnectedAccountAccess.MailWrite,
                    [GoogleAccountProvider.MailCleanupScope], typeof(IMailMoveFeature))
                .AddAccountScopes(ConnectedAccountProviders.Google, ConnectedAccountAccess.CalendarRead,
                    [GoogleAccountProvider.CalendarReadScope], typeof(ICalendarReadFeature))
                .AddAccountScopes(ConnectedAccountProviders.Google, ConnectedAccountAccess.TasksRead,
                    [GoogleTasks.ReadScope], typeof(ITaskReadFeature))
                .AddAccountScopes(ConnectedAccountProviders.Google, ConnectedAccountAccess.TasksWrite,
                    [GoogleTasks.WriteScope], typeof(ITaskWriteFeature))
                .AddFeatureProvider<IAccountFeatureContext, GoogleAccountFeatures>()
                .AddProviderHttpClient(CalendarClientName)
                .AddProviderHttpClient(TasksClientName);
        }
    }
}
