using TayOs.Google;
using TayOs.Providers.Microsoft;

namespace TayOs.Services;

internal static class MailboxCleanupWriter
{
    /// <summary>
    /// Moving mail needs write access, requested only when the owner enables cleanup for a connection. Mail.ReadWrite never
    /// sends (Mail.Send); gmail.modify changes labels and moves mail to Trash, but can't send or permanently delete.
    /// </summary>
    public static IServiceCollection AddConnectedAccountScopes(IServiceCollection services) => services
        .AddConnectedAccountScopes(ConnectedAccountProviders.Graph, ConnectedAccountCapabilities.Mail,
            ConnectedAccountScopeUse.Cleanup, GraphAccountProvider.MailCleanupScope)
        .AddConnectedAccountScopes(ConnectedAccountProviders.Google, ConnectedAccountCapabilities.Mail,
            ConnectedAccountScopeUse.Cleanup, GoogleAccountProvider.MailCleanupScope);
}
