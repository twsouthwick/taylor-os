using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Data;
using TayOs.Services;

namespace TayOs.Components.Panes.Accounts;

internal static class AccountsPaneInputs
{
    internal static IServiceCollection AddAccountsPaneInputs(this IServiceCollection services)
    {
        services.AddOptions<ConnectedAccountScopeOptions>();
        services.TryAddSingleton<ConnectedAccountScopes>();
        services.TryAddScoped<IAccountsPaneSource, AccountsPaneSource>();
        return services;
    }

    private sealed class AccountsPaneSource(ConnectedAccountSettings settings, ConnectedAccountScopes scopes, ITayOsUser user,
        IMailSettings? mail = null) : IAccountsPaneSource
    {
        public IReadOnlyList<AccountProvider> EnabledProviders { get; } =
            settings.Enabled.Select(provider => new AccountProvider(provider.Provider.Kind.Label,
                $"{ConnectedAccountOAuth.RoutePrefix}/{provider.ProviderId}/connect",
                scopes.HasOptional(provider.ProviderId) ? $"{ConnectedAccountOAuth.RoutePrefix}/{provider.ProviderId}/connect-mail" : null)).ToArray();

        public async Task<PaneAccount[]> ListAsync(CancellationToken ct)
        {
            var accounts = await user.Accounts.ListAsync(ct);
            var cleanupEnabled = mail is null ? new HashSet<string>() : await mail.CleanupEnabledAsync(ct);
            return accounts.Select(account =>
            {
                var registration = settings.Find(account.Provider);
                var reconnect = registration is null ? null : $"{ConnectedAccountOAuth.RoutePrefix}/{account.Provider}/reconnect/{account.Alias}";
                var calendar = account.Capabilities.HasFlag(ConnectedAccountCapabilities.Calendar);
                var offerCalendar = !calendar && registration is not null && scopes.Supports(account.Provider, ConnectedAccountCapabilities.Calendar);
                return new PaneAccount(account.DisplayName, settings.Label(account.Provider), reconnect,
                    $"{ConnectedAccountOAuth.RoutePrefix}/remove/{account.Alias}",
                    registration is not null && scopes.Cleanup(account.Provider).Length > 0
                        ? $"{ConnectedAccountOAuth.RoutePrefix}/{account.Provider}/enable-cleanup/{account.Alias}" : null,
                    cleanupEnabled.Contains(account.Alias), calendar,
                    // A reconnect requests mail and calendar together, so it is how an older grant gains calendar.
                    offerCalendar ? reconnect : null,
                    // Renews mail access for owners who can't grant calendar access.
                    offerCalendar ? $"{ConnectedAccountOAuth.RoutePrefix}/{account.Provider}/reconnect-mail/{account.Alias}" : null);
            }).ToArray();
        }
    }
}
