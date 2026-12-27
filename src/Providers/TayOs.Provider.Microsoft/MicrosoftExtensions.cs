using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Plugins;
using TayOs.Tasks;

namespace TayOs.Provider.Microsoft;

public static class MicrosoftExtensions
{
    internal const string CalendarClientName = "GraphCalendarProvider";
    internal const string CalendarWriteClientName = "GraphCalendarChanges";
    internal const string TasksClientName = "GraphTasks";
    private const string ScopePrefix = "https://graph.microsoft.com/";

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
            services.AddHttpClient(TasksClientName, client => client.Timeout = TimeSpan.FromSeconds(25))
                .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
                .RemoveAllLoggers();
            // Mail.ReadWrite permits moves but never sending.
            return tayOs.AddDbModelPlugin<MicrosoftAccountModel>()
                .AddAccountProvider<GraphAccountProvider, MicrosoftAccountRow>(GraphAccountProvider.ProviderKind,
                    GraphAccountProvider.ReadConfiguration, "Outlook mail and calendars, and Microsoft To Do.",
                    [typeof(IInboxChangesFeature), typeof(IMailFoldersFeature), typeof(IConversationFeature),
                        typeof(IMessageBodyFeature), typeof(IRawMessageFeature), typeof(IMessageLinkFeature), typeof(IMailMoveFeature),
                        typeof(ICalendarReadFeature), typeof(ICalendarWriteFeature), typeof(ITaskReadFeature), typeof(ITaskWriteFeature)],
                    GraphAccountProvider.Metadata)
                .AddAccountScopeNormalizer(ConnectedAccountProviders.Graph, scope =>
                    scope.StartsWith(ScopePrefix, StringComparison.Ordinal) ? scope[ScopePrefix.Length..] : scope)
                .AddAccountScopes(ConnectedAccountProviders.Graph, ConnectedAccountAccess.MailRead,
                    [GraphAccountProvider.MailReadScope], typeof(IInboxChangesFeature), typeof(IMailFoldersFeature), typeof(IConversationFeature),
                    typeof(IMessageBodyFeature),                     typeof(IRawMessageFeature), typeof(IMessageLinkFeature))
                .AddAccountScopes(ConnectedAccountProviders.Graph, ConnectedAccountAccess.MailWrite,
                    [GraphAccountProvider.MailCleanupScope], typeof(IMailMoveFeature))
                .AddAccountScopes(ConnectedAccountProviders.Graph, ConnectedAccountAccess.CalendarRead,
                    [GraphAccountProvider.CalendarReadScope], typeof(ICalendarReadFeature))
                .AddAccountScopes(ConnectedAccountProviders.Graph, ConnectedAccountAccess.CalendarWrite,
                    [GraphAccountProvider.CalendarWriteScope], typeof(ICalendarWriteFeature))
                .AddAccountScopes(ConnectedAccountProviders.Graph, ConnectedAccountAccess.TasksRead,
                    [GraphAccountProvider.TasksReadScope], typeof(ITaskReadFeature))
                .AddAccountScopes(ConnectedAccountProviders.Graph, ConnectedAccountAccess.TasksWrite,
                    [GraphAccountProvider.TasksWriteScope], typeof(ITaskWriteFeature))
                .AddFeatureProvider<IAccountFeatureContext, GraphAccountFeatures>()
                .AddProviderHttpClient(CalendarClientName);
        }
    }
}
